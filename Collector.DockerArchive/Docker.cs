// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;
using Collector.Kernel;
using Core.Kernel.Exceptions;
using Library.Skopeo;
using Library.Skopeo.Exceptions;
using Library.Skopeo.Models;

namespace Collector.DockerArchive;

/// <summary>
///   Handles docker archive collection operations: copies an image with all
///   its platforms and stores it as an OCI image layout tarball.
/// </summary>
public class Docker {
  private const string C_SCHEME_ = "docker-archive://";

  /* Working directories of requests, below the module directory. */
  private const string C_WORK_PREFIX_ = "work-";

  private readonly string dir_;
  private readonly FileSystem fs_;
  private readonly ILogger<Docker> logger_;
  private readonly SkopeoClient skopeo_;

  /// <summary>
  ///   Initializes a new instance of the <see cref="Docker" /> class.
  /// </summary>
  /// <param name="fs">The file system.</param>
  /// <param name="skopeo">The Skopeo client.</param>
  /// <param name="logger">The logger.</param>
  public Docker(FileSystem fs, SkopeoClient skopeo, ILogger<Docker> logger) {
    fs_ = fs;
    skopeo_ = skopeo;
    dir_ = fs_.GetModuleDir(ArchiveKey.C_MODULE, true);
    logger_ = logger;
    RemoveLeftovers();
  }

  /// <summary>
  ///   Copies an image and stores it as an archive in S3, unless it is
  ///   stored already and the request isn't forced. A stored archive is not
  ///   compared with the registry, so a moving tag such as <c>latest</c> is
  ///   only refreshed by a forced request.
  /// </summary>
  /// <param name="request">
  ///   The delivery, with a location like
  ///   <c>docker-archive://&lt;registry&gt;/&lt;repository&gt;:&lt;tag&gt;</c>,
  ///   optionally with <c>@sha256:...</c>.
  /// </param>
  /// <param name="token">Cancels the request.</param>
  /// <returns>
  ///   A task that represents the asynchronous operation. The task result
  ///   is true: the archive is stored and linked, or the request was
  ///   dropped (see the log).
  /// </returns>
  /// <exception cref="ArtifactStorageException">
  ///   The archive or its delta link could not be stored.
  /// </exception>
  public async Task<bool> GetArchive(ArchiveRequest request,
                                     CancellationToken token = default) {
    request.attempts++;
    string location = request.location;
    if (!TryParseLocation(location, out ImageReference? reference)) {
      return true;
    }

    string key = ArchiveKey.Encode(reference);
    if (request.stored) {
      /* An earlier attempt of this delivery stored the archive and failed
         on its delta link; copying again would only cost another pull. */
      await Link(location, reference, key);
      return true;
    }

    if (!request.force && await fs_.Exists(key)) {
      /* An earlier attempt or delivery may have stored the archive and then
         failed to record its delta link; without the link it would never be
         transferred. */
      if (request.handled_before) {
        await Link(location, reference, key);
      }

      logger_.LogDebug(
        "Skipped {Location}: {Key} is already stored; Force collect copies it again",
        location,
        key
      );
      return true;
    }

    /* A new, empty directory per attempt: nothing a failed or crashed
       attempt left behind can end up in an archive. */
    string work = Path.Join(dir_, $"{C_WORK_PREFIX_}{Guid.NewGuid():N}");
    string image_dir = Path.Join(work, "image");
    string temp_dir = Path.Join(work, "tmp");
    try {
      Directory.CreateDirectory(temp_dir);
      string upstream;
      try {
        upstream = await skopeo_.GetDigest(reference, token);
        await skopeo_.CopyToDirectory(reference, image_dir, temp_dir, token);
      } catch (SkopeoImageMissingException ex) {
        logger_.LogWarning(
          "{Location} not found: {Error}",
          location,
          ex.Message
        );
        return true;
      }

      OciArchive archive = OciArchive.FromDirectory(
        image_dir,
        reference,
        DateTimeOffset.UtcNow
      );
      if (archive.Digest != upstream) {
        /* The tag moved while it was copied; the copy is consistent. */
        logger_.LogInformation(
          "{Reference} moved from {Before} to {After} during the copy",
          reference,
          upstream,
          archive.Digest
        );
      }

      await PushToStorage(key, archive, reference);
      request.stored = true;
      await Link(location, reference, key);
      return true;
    } finally {
      Delete(work);
    }
  }

  /// <summary>
  ///   Records the delta link of a stored archive. Throws when it can't, so
  ///   the request is retried and the archive is not left out of transfers.
  /// </summary>
  private async Task Link(string location, ImageReference reference,
                          string key) {
    if (!await fs_.CreateDeltaLink(
          ArchiveKey.C_MODULE,
          location,
          key,
          ArchiveKey.EncodeStoragePath(reference)
        )) {
      throw new ArtifactStorageException(
        $"Stored {key} but could not record its delta link; retrying"
      );
    }
  }

  /// <summary>
  ///   Parses the location; logs and returns false for one that cannot be
  ///   collected.
  /// </summary>
  private bool TryParseLocation(string location,
                                [NotNullWhen(true)]
                                out ImageReference? reference) {
    reference = null;
    if (!location.StartsWith(C_SCHEME_, StringComparison.OrdinalIgnoreCase)) {
      logger_.LogWarning(
        "{Location} is not a docker-archive:// location",
        location
      );
      return false;
    }

    if (!ImageReference.TryParse(
          location[C_SCHEME_.Length..],
          out reference,
          out string? problem
        )) {
      logger_.LogWarning(
        "{Location} is not a valid image reference: {Problem}",
        location,
        problem
      );
      return false;
    }

    if (reference.Tag == null && reference.Digest == null) {
      logger_.LogWarning("{Location} names no tag or digest", location);
      return false;
    }

    return true;
  }

  /// <summary>
  ///   Uploads the archive, read from the copied files while it is sent.
  /// </summary>
  private async Task PushToStorage(string key, OciArchive archive,
                                   ImageReference reference) {
    logger_.LogInformation(
      "Storing {Reference} ({MediaType} {Digest}, {Blobs} blobs, " +
      "{Bytes:N0} bytes) as {Key}",
      reference,
      archive.MediaType,
      archive.Digest,
      archive.BlobCount,
      archive.Length,
      key
    );
    await using Stream stream = archive.OpenRead();
    bool success = await fs_.PutFile(
                     key,
                     stream,
                     new Dictionary<string, string> {
                       ["reference"] = reference.ToString(),
                       ["digest"] = archive.Digest
                     }
                   );
    /* If S3 upload failed */
    if (!success) {
      throw new ArtifactStorageException($"Failed to upload {key}");
    }
  }

  /// <summary>
  ///   Removes the working directories of requests that were interrupted
  ///   (the service stopped or crashed), and tarballs of older releases.
  /// </summary>
  private void RemoveLeftovers() {
    foreach (string entry in Directory.EnumerateFileSystemEntries(dir_)) {
      logger_.LogInformation("Removing leftover {Path}", entry);
      Delete(entry);
    }
  }

  private void Delete(string path) {
    try {
      if (Directory.Exists(path)) {
        Directory.Delete(path, true);
      } else if (File.Exists(path)) {
        File.Delete(path);
      }
    } catch (Exception ex) {
      logger_.LogError(ex, "Failed to delete temporary data: {Path}", path);
    }
  }
}