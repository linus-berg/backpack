// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Amazon.Runtime;
using Amazon.S3;
using Collector.Kernel.Storage;
using Core.Kernel;
using Core.Kernel.Exceptions;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Registry;

namespace Collector.Kernel;

/// <summary>
///   Stores collected files in the S3 bucket (<see cref="S3Storage" />).
///   When S3 fails, a storage call keeps trying for up to 10 minutes, so a
///   collector whose consumers all wait on storage stops taking messages and
///   the rest stay in its queue; once S3 answers again they carry on. After
///   that the call throws <see cref="ArtifactStorageException" />, which the
///   endpoints redeliver every 15 minutes for a day instead of losing the
///   request. A key that doesn't exist is not a failure.
/// </summary>
public class FileSystem {
  /* Shorter than RabbitMQ's default delivery acknowledgement timeout (30
     minutes), after which it would close the channel. */
  private static readonly TimeSpan S_WAIT_FOR_STORAGE_ = TimeSpan.FromMinutes(10);
  private static readonly TimeSpan S_STORAGE_RETRY_ = TimeSpan.FromSeconds(15);

  private readonly string? base_dir_ =
    Configuration.GetBackpackVariable(CoreVariables.BP_COLLECTOR_DIRECTORY);

  private readonly ILogger<FileSystem> logger_;
  private readonly S3Storage storage_backend_;
  private readonly ResiliencePipeline<bool> storage_pipeline_;

  /// <summary>
  ///   Initializes a new instance of the <see cref="FileSystem" /> class.
  /// </summary>
  /// <param name="storage_backend">The bucket to store in.</param>
  /// <param name="polly">The resilience pipeline provider.</param>
  /// <param name="logger">Logger.</param>
  public FileSystem(S3Storage storage_backend,
                    ResiliencePipelineProvider<string> polly,
                    ILogger<FileSystem> logger) {
    storage_backend_ = storage_backend;
    storage_pipeline_ = polly.GetPipeline<bool>("storage-pipeline");
    logger_ = logger;
  }

  /// <summary>
  ///   Checks if a file or directory exists at the specified path.
  /// </summary>
  /// <param name="path">The path to check.</param>
  /// <returns>True if it exists; otherwise, false.</returns>
  public async Task<bool> Exists(string path) {
    return await Storage("checking", path, () => storage_backend_.ExistsAsync(path));
  }

  /// <summary>
  ///   Writes a string to a file at the specified path.
  /// </summary>
  /// <param name="path">The path where the string will be written.</param>
  /// <param name="content">The string content to write.</param>
  /// <param name="metadata">Optional metadata to store with the file.</param>
  /// <returns>True if the operation was successful; otherwise, false.</returns>
  public async Task<bool> PutString(string path, string content,
                                   IDictionary<string, string>? metadata =
                                     null) {
    using MemoryStream stream = new(Encoding.UTF8.GetBytes(content));
    return await PutFile(path, stream, metadata);
  }

  /// <summary>
  ///   Writes a stream to a file at the specified path.
  /// </summary>
  /// <param name="path">The path where the stream will be written.</param>
  /// <param name="stream">The stream content to write.</param>
  /// <param name="metadata">Optional metadata to store with the file.</param>
  /// <returns>True if the operation was successful; otherwise, false.</returns>
  public async Task<bool> PutFile(string path, Stream stream,
                                 IDictionary<string, string>? metadata = null) {
    /* The storage pipeline retries the upload, so the content has to be
       replayable. A forward-only stream (an HTTP response body) is drained by
       the first attempt, which would leave every later attempt uploading an
       empty object and still reporting success, so it is spooled to disk once
       here, outside the pipeline, and rewound per attempt by the backend. */
    Stream? spool = stream.CanSeek ? null : await SpoolToDisk(stream);
    try {
      return await Storage(
               "storing",
               path,
               () => storage_pipeline_.ExecuteAsync(
                 static async (state, token) =>
                   await state.storage_backend_.SaveFileAsync(
                     state.path,
                     state.stream,
                     state.metadata,
                     token
                   ),
                 (storage_backend_, path, stream: spool ?? stream, metadata)
               ).AsTask()
             );
    } finally {
      if (spool != null) {
        await spool.DisposeAsync();
      }
    }
  }

  /// <summary>
  ///   Buffers a forward-only stream to a temporary file so that it can be
  ///   replayed if the upload is retried. Errors reading the source (such as
  ///   a download that ends early) are thrown as they are, for the caller to
  ///   judge; errors of the temp disk are storage failures.
  /// </summary>
  /// <param name="stream">The stream to buffer.</param>
  /// <returns>A seekable stream positioned at the start of the content.</returns>
  private static async Task<Stream> SpoolToDisk(Stream stream) {
    FileStream spool;
    try {
      spool = File.Create(Path.GetTempFileName(), 8192, FileOptions.DeleteOnClose);
    } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
      throw new ArtifactStorageException(
        $"Could not create a temp file to buffer the download ({e.Message})",
        e
      );
    }

    byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
    try {
      int read;
      while ((read = await stream.ReadAsync(buffer)) > 0) {
        try {
          await spool.WriteAsync(buffer.AsMemory(0, read));
        } catch (IOException e) {
          throw new ArtifactStorageException(
            $"Could not write the temp file that buffers the download ({e.Message})",
            e
          );
        }
      }

      spool.Seek(0, SeekOrigin.Begin);
    } catch (Exception) {
      await spool.DisposeAsync();
      throw;
    } finally {
      ArrayPool<byte>.Shared.Return(buffer);
    }

    return spool;
  }

  /// <summary>
  ///   Runs a storage call. While S3 fails it tries again every 15 seconds
  ///   for up to 10 minutes, then throws <see cref="ArtifactStorageException" />.
  ///   A key or bucket that doesn't exist is passed on unchanged.
  /// </summary>
  private async Task<T> Storage<T>(string what, string path,
                                   Func<Task<T>> call) {
    DateTime started = DateTime.UtcNow;
    DateTime next_warning = started;
    for (int attempt = 1;; attempt++) {
      try {
        T result = await call();
        if (attempt > 1) {
          logger_.LogInformation(
            "S3 answers again; {What} {Path} succeeded after {Seconds:N0} s",
            what,
            path,
            (DateTime.UtcNow - started).TotalSeconds
          );
        }

        return result;
      } catch (Exception e) when (IsStorageFailure(e)) {
        if (DateTime.UtcNow - started >= S_WAIT_FOR_STORAGE_) {
          throw new ArtifactStorageException(
            $"S3 failed while {what} {path} for {S_WAIT_FOR_STORAGE_.TotalMinutes:N0} minutes ({e.GetType().Name}: {e.Message})",
            e
          );
        }

        if (DateTime.UtcNow >= next_warning) {
          next_warning = DateTime.UtcNow.AddMinutes(1);
          logger_.LogWarning(
            "S3 failed while {What} {Path} ({Error}); waiting for it, which pauses this request",
            what,
            path,
            e.Message
          );
        }

        await Task.Delay(S_STORAGE_RETRY_);
      }
    }
  }

  private static bool IsStorageFailure(Exception e) {
    return e is not ArtifactStorageException &&
           /* A key or bucket that doesn't exist is an answer, not a failure. */
           e is not AmazonS3Exception { StatusCode: HttpStatusCode.NotFound } &&
           e is AmazonServiceException or AmazonClientException
             or HttpRequestException or IOException or SocketException
             or TimeoutException or TaskCanceledException;
  }


  /// <summary>
  ///   Gets the daily deposit path for deltas of a specific module.
  /// </summary>
  /// <param name="module">The module name.</param>
  /// <returns>The relative path for the daily delta deposit.</returns>
  private string GetDeltaDeposit(string module) {
    string daily_deposit = Path.Join("delta", module);
    return Path.Join(daily_deposit, DateTime.UtcNow.ToString("yyyy_MM_dd"));
  }

  /// <summary>
  ///   Creates a delta link for a given module and artifact URI.
  /// </summary>
  /// <param name="module">The module name.</param>
  /// <param name="uri_str">The URI of the artifact.</param>
  /// <param name="artifact_path">
  ///   The storage path the artifact was actually written to. Callers that
  ///   derive their own upload path must pass it, otherwise the link records a
  ///   second, independent derivation that can disagree with the real key. When
  ///   omitted it falls back to <see cref="GetArtifactPath" />.
  /// </param>
  /// <param name="storage_path">
  ///   The file's storage path override, if any. The link is named after it,
  ///   so the delta folder has the same layout as the stored files.
  /// </param>
  /// <returns>True if the link was created; otherwise, false.</returns>
  /// <exception cref="InvalidStoragePathException">
  ///   <paramref name="storage_path" /> is set and invalid.
  /// </exception>
  public async Task<bool> CreateDeltaLink(string module, string uri_str,
                                          string? artifact_path = null,
                                          string? storage_path = null) {
    string location = GetLocation(module, uri_str, storage_path);
    string daily_deposit = GetDeltaDeposit(module);
    string link = Path.Join(daily_deposit, location);
    /* The backend normalizes every key it writes, so the recorded target has to
       be normalized identically or it names a key that does not exist. */
    string target = S3Storage.NormalizePath(
      artifact_path ?? GetModulePath(module, location)
    );
    return await CreateS3Link(link, target);
  }

  /// <summary>
  ///   Creates a link in S3 by writing a target path into a link file.
  /// </summary>
  /// <param name="link">The link file path.</param>
  /// <param name="target">The target path.</param>
  /// <returns>True if the operation was successful; otherwise, false.</returns>
  private async Task<bool> CreateS3Link(string link, string target) {
    return await PutString(link, target);
  }

  /// <summary>
  ///   Gets the full path for an artifact based on its module and URI, or on
  ///   its storage path override when it has one.
  /// </summary>
  /// <param name="module">The module name.</param>
  /// <param name="uri_str">The URI of the artifact.</param>
  /// <param name="storage_path">
  ///   Where to store it within the module instead of the path derived from
  ///   the URI; null or empty for none.
  /// </param>
  /// <returns>The full storage path for the artifact.</returns>
  /// <exception cref="UriFormatException"><paramref name="uri_str" /> is not a URL.</exception>
  /// <exception cref="InvalidStoragePathException">
  ///   <paramref name="storage_path" /> is set and invalid.
  /// </exception>
  public string GetArtifactPath(string module, string uri_str,
                                string? storage_path = null) {
    return GetModulePath(module, GetLocation(module, uri_str, storage_path));
  }

  /// <summary>
  ///   Where a file goes within its module: the storage path override when
  ///   it has one, otherwise the <c>&lt;host&gt;&lt;path&gt;</c> of its URI.
  ///   The URI is parsed either way, so an invalid one is rejected the same
  ///   with or without an override.
  /// </summary>
  private string GetLocation(string module, string uri_str,
                             string? storage_path) {
    Uri uri = new(uri_str);
    if (!StoragePath.IsSet(storage_path)) {
      return GetDiskLocation(uri);
    }

    StoragePath.Validate(storage_path, module);
    return storage_path;
  }

  /// <summary>
  ///   Retrieves the size of a file in bytes.
  /// </summary>
  /// <param name="filepath">The path of the file.</param>
  /// <returns>The size of the file in bytes.</returns>
  /// <exception cref="InvalidOperationException">Thrown when file information cannot be retrieved.</exception>
  public async Task<long> GetFileSize(string filepath) {
    FileSpec spec = await GetFileInfo(filepath) ??
                    throw new InvalidOperationException();
    return spec.size;
  }

  /// <summary>
  ///   Retrieves information about a file.
  /// </summary>
  /// <param name="filepath">The path of the file.</param>
  /// <returns>The file specification, or null if it doesn't exist.</returns>
  public async Task<FileSpec?> GetFileInfo(string filepath) {
    return await Storage("reading", filepath, () => storage_backend_.GetFileInfoAsync(filepath));
  }

  /// <summary>
  ///   Determines the disk location based on a URI.
  /// </summary>
  /// <param name="uri">The URI to parse.</param>
  /// <returns>A string representing the disk location.</returns>
  private string GetDiskLocation(Uri uri) {
    return $"{uri.Host}{CleanFilepath(uri.LocalPath)}";
  }

  /// <summary>
  ///   Cleans a file path by removing special markers.
  /// </summary>
  /// <param name="location">The file path to clean.</param>
  /// <returns>The cleaned file path.</returns>
  private string CleanFilepath(string location) {
    return Regex.Replace(location, @"\/-\/", "/");
  }

  /// <summary>
  ///   Combines a module name and a file path into a module-specific path.
  /// </summary>
  /// <param name="module">The module name.</param>
  /// <param name="filepath">The file path.</param>
  /// <returns>The combined path.</returns>
  private string GetModulePath(string module, string filepath) {
    return Path.Join(module, filepath);
  }

  /// <summary>
  ///   Gets the directory path for a module, optionally creating it.
  /// </summary>
  /// <param name="module">The module name.</param>
  /// <param name="create">Whether to create the directory if it doesn't exist.</param>
  /// <returns>The full directory path for the module.</returns>
  public string GetModuleDir(string module, bool create = false) {
    string dir = Path.Join(base_dir_, module);
    if (create) {
      Directory.CreateDirectory(dir);
    }

    return dir;
  }
}