// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Library.Skopeo.Models;

namespace Collector.DockerArchive;

/// <summary>
///   The image a <c>skopeo copy --all --preserve-digests ... dir:</c> wrote,
///   as an OCI image layout in a tar file: <c>oci-layout</c>,
///   <c>index.json</c> and every manifest and blob under
///   <c>blobs/sha256/&lt;hex&gt;</c>, byte for byte as the registry served
///   them, so every digest stays the upstream one.
/// </summary>
/// <remarks>
///   skopeo's own <c>oci-archive:</c> cannot be used: it refuses to store
///   Docker media types (manifest lists, schema 2) without converting them,
///   which changes their digests. The tar is never written to disk: it is
///   read from the directory's files while it is uploaded
///   (<see cref="OpenRead" />), so an image needs its size in disk space
///   only once.
/// </remarks>
public sealed partial class OciArchive {
  /// <summary>
  ///   Annotation on the <c>index.json</c> descriptor: the full, normalised
  ///   reference (<c>registry/repository[:tag][@digest]</c>).
  /// </summary>
  public const string C_REFERENCE_ANNOTATION =
    "io.github.linus-berg.bento.reference";

  /// <summary>
  ///   Annotation on the <c>index.json</c> descriptor: when the image was
  ///   exported from its registry (RFC 3339, UTC). Orders several exports of
  ///   a tag that moves.
  /// </summary>
  public const string C_EXPORTED_ANNOTATION =
    "io.github.linus-berg.bento.exported";

  /// <summary>The OCI annotation, also set to the full reference.</summary>
  public const string C_REF_NAME_ANNOTATION =
    "org.opencontainers.image.ref.name";

  private const string C_TOP_MANIFEST_ = "manifest.json";
  private const string C_CHILD_SUFFIX_ = ".manifest.json";
  private const string C_OCI_INDEX_ = "application/vnd.oci.image.index.v1+json";

  private const string C_OCI_MANIFEST_ =
    "application/vnd.oci.image.manifest.v1+json";

  private const string C_DOCKER_LIST_ =
    "application/vnd.docker.distribution.manifest.list.v2+json";

  private const string C_SCHEMA1_ =
    "application/vnd.docker.distribution.manifest.v1+json";

  private const string C_SCHEMA1_SIGNED_ =
    "application/vnd.docker.distribution.manifest.v1+prettyjws";

  /* The OCI spec's limit; registries refuse larger manifests. */
  private const int C_MAX_MANIFEST_BYTES_ = 4 * 1024 * 1024;

  /* "+" in media types as it is, like other tools write it. */
  private static readonly JsonSerializerOptions S_JSON_ = new() {
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
  };

  private static readonly byte[] S_LAYOUT_ =
    """{"imageLayoutVersion":"1.0.0"}"""u8.ToArray();

  private readonly List<Entry> entries_;

  private OciArchive(List<Entry> entries, string digest, string media_type) {
    entries_ = entries;
    Digest = digest;
    MediaType = media_type;
    Length = TarStream.Measure(entries);
  }

  /// <summary>Digest of the top-level manifest or index.</summary>
  public string Digest { get; }

  /// <summary>Media type of the top-level manifest or index.</summary>
  public string MediaType { get; }

  /// <summary>Size of the tar file in bytes.</summary>
  public long Length { get; }

  /// <summary>Number of manifests and blobs in the archive.</summary>
  public int BlobCount => entries_.Count(e => !e.IsDirectory) - 2;

  /// <summary>
  ///   Checks what skopeo wrote and lays out the archive.
  /// </summary>
  /// <param name="dir">The <c>dir:</c> destination of skopeo.</param>
  /// <param name="reference">The reference to record in the archive.</param>
  /// <param name="exported">When the image was copied.</param>
  /// <returns>The archive, ready to be read.</returns>
  /// <exception cref="InvalidDataException">
  ///   The directory does not hold a complete image.
  /// </exception>
  public static OciArchive FromDirectory(string dir, ImageReference reference,
                                         DateTimeOffset exported) {
    string top_path = Path.Join(dir, C_TOP_MANIFEST_);
    if (!File.Exists(top_path)) {
      throw new InvalidDataException($"{top_path} is missing");
    }

    byte[] top = ReadManifest(top_path);
    string top_digest = ComputeDigest(top);
    string top_type = DetectMediaType(top, null);
    Dictionary<string, Entry> manifests = new(StringComparer.Ordinal);
    Dictionary<string, Entry> blobs = new(StringComparer.Ordinal);
    manifests[top_digest] = Entry.FromBytes(BlobName(top_digest), top);
    Walk(dir, top, top_type, manifests, blobs, 0);

    JsonObject annotations = new() {
      [C_REF_NAME_ANNOTATION] = reference.ToString(),
      [C_REFERENCE_ANNOTATION] = reference.ToString(),
      [C_EXPORTED_ANNOTATION] = exported.UtcDateTime.ToString(
        "yyyy-MM-ddTHH:mm:ss.fffZ",
        CultureInfo.InvariantCulture
      )
    };
    JsonObject index = new() {
      ["schemaVersion"] = 2,
      ["mediaType"] = C_OCI_INDEX_,
      ["manifests"] = new JsonArray(
        new JsonObject {
          ["mediaType"] = top_type,
          ["digest"] = top_digest,
          ["size"] = top.Length,
          ["annotations"] = annotations
        }
      )
    };

    /* index.json comes first so that a reader learns the reference before
       the blobs, then the manifests, then the blobs. */
    List<Entry> entries = [
      Entry.FromBytes("oci-layout", S_LAYOUT_),
      Entry.FromBytes(
        "index.json",
        Encoding.UTF8.GetBytes(index.ToJsonString(S_JSON_))
      ),
      /* Explicit folders: some readers (skopeo, when not run as root) cannot
         create them implicitly. */
      Entry.Directory("blobs/"),
      Entry.Directory("blobs/sha256/")
    ];
    entries.AddRange(manifests.Values);
    entries.AddRange(blobs.Values);
    long mtime = exported.ToUnixTimeSeconds();
    foreach (Entry entry in entries) {
      entry.Mtime = mtime;
    }

    return new OciArchive(entries, top_digest, top_type);
  }

  /// <summary>
  ///   A seekable stream of the tar file, which can be read (and rewound)
  ///   as often as needed, e.g. by a retried upload.
  /// </summary>
  /// <returns>The stream; dispose it to close the files.</returns>
  public Stream OpenRead() {
    return new TarStream(entries_, Length);
  }

  /// <summary>
  ///   Adds the children of a manifest list or index, and the config and
  ///   layers of an image manifest, checking that skopeo wrote all of them.
  /// </summary>
  private static void Walk(string dir, byte[] manifest, string media_type,
                           Dictionary<string, Entry> manifests,
                           Dictionary<string, Entry> blobs, int depth) {
    if (depth > 8) {
      throw new InvalidDataException("Image indexes are nested too deeply");
    }

    JsonNode root = JsonNode.Parse(manifest) ??
                    throw new InvalidDataException("A manifest is empty");
    if (media_type is C_OCI_INDEX_ or C_DOCKER_LIST_) {
      foreach (JsonNode? child in root["manifests"]?.AsArray() ?? []) {
        (string digest, long size, string? type) = ReadDescriptor(child);
        if (manifests.ContainsKey(digest)) {
          continue;
        }

        string path = Path.Join(dir, Hex(digest) + C_CHILD_SUFFIX_);
        if (!File.Exists(path)) {
          throw new InvalidDataException(
            $"The manifest {digest} of the index is missing"
          );
        }

        byte[] bytes = ReadManifest(path);
        if (bytes.Length != size || ComputeDigest(bytes) != digest) {
          throw new InvalidDataException(
            $"The manifest {digest} does not match its descriptor"
          );
        }

        manifests[digest] = Entry.FromBytes(BlobName(digest), bytes);
        Walk(
          dir,
          bytes,
          DetectMediaType(bytes, type),
          manifests,
          blobs,
          depth + 1
        );
      }

      return;
    }

    if (media_type is C_SCHEMA1_ or C_SCHEMA1_SIGNED_) {
      foreach (JsonNode? layer in root["fsLayers"]?.AsArray() ?? []) {
        string digest = layer?["blobSum"]?.GetValue<string>() ??
                        throw new InvalidDataException("A layer has no digest");
        AddBlob(dir, digest, null, null, blobs);
      }

      return;
    }

    List<JsonNode?> descriptors = [root["config"]];
    descriptors.AddRange(root["layers"]?.AsArray() ?? []);
    foreach (JsonNode? descriptor in descriptors) {
      if (descriptor == null) {
        continue;
      }

      (string digest, long size, string? type) = ReadDescriptor(descriptor);
      AddBlob(dir, digest, size, type, blobs);
    }
  }

  private static void AddBlob(string dir, string digest, long? size,
                              string? media_type,
                              Dictionary<string, Entry> blobs) {
    if (blobs.ContainsKey(digest)) {
      return;
    }

    string path = Path.Join(dir, Hex(digest));
    FileInfo file = new(path);
    if (!file.Exists) {
      /* Layers that may not be redistributed (Windows base layers of old
         images) are not copied by skopeo; the image is still usable where
         the layer can be fetched from its own URL. */
      if (media_type != null &&
          (media_type.Contains("nondistributable") ||
           media_type.Contains("foreign"))) {
        return;
      }

      throw new InvalidDataException($"The blob {digest} is missing");
    }

    if (size != null && file.Length != size) {
      throw new InvalidDataException(
        $"The blob {digest} has {file.Length} bytes instead of {size}"
      );
    }

    blobs[digest] = Entry.FromFile(BlobName(digest), path, file.Length);
  }

  private static (string Digest, long Size, string? MediaType)
    ReadDescriptor(JsonNode? descriptor) {
    string? digest = descriptor?["digest"]?.GetValue<string>();
    if (digest == null || !DigestRegex().IsMatch(digest)) {
      throw new InvalidDataException(
        $"A descriptor has no sha256 digest ('{digest}')"
      );
    }

    long size = descriptor!["size"]?.GetValue<long>() ??
                throw new InvalidDataException($"{digest} has no size");
    return (digest, size, descriptor["mediaType"]?.GetValue<string>());
  }

  /// <summary>
  ///   The manifest's own <c>mediaType</c>, else the descriptor's, else what
  ///   its structure says.
  /// </summary>
  private static string DetectMediaType(byte[] manifest,
                                        string? descriptor_type) {
    using JsonDocument document = JsonDocument.Parse(manifest);
    JsonElement root = document.RootElement;
    if (root.TryGetProperty("mediaType", out JsonElement type) &&
        type.ValueKind == JsonValueKind.String) {
      return type.GetString()!;
    }

    if (descriptor_type != null) {
      return descriptor_type;
    }

    if (root.TryGetProperty("schemaVersion", out JsonElement version) &&
        version.ValueKind == JsonValueKind.Number &&
        version.GetInt32() == 1) {
      return root.TryGetProperty("signatures", out _)
               ? C_SCHEMA1_SIGNED_
               : C_SCHEMA1_;
    }

    return root.TryGetProperty("manifests", out _)
             ? C_OCI_INDEX_
             : C_OCI_MANIFEST_;
  }

  private static byte[] ReadManifest(string path) {
    if (new FileInfo(path).Length > C_MAX_MANIFEST_BYTES_) {
      throw new InvalidDataException($"{path} is larger than 4 MiB");
    }

    return File.ReadAllBytes(path);
  }

  private static string ComputeDigest(byte[] content) {
    return "sha256:" +
           Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
  }

  private static string Hex(string digest) {
    return digest["sha256:".Length..];
  }

  private static string BlobName(string digest) {
    return "blobs/sha256/" + Hex(digest);
  }

  [GeneratedRegex("^sha256:[a-f0-9]{64}$")]
  private static partial Regex DigestRegex();

  /// <summary>A file in the archive, from memory or from disk.</summary>
  internal sealed class Entry {
    public required string Name { get; init; }
    public byte[]? Content { get; private init; }
    public string? Path { get; private init; }
    public required long Size { get; init; }
    public long Mtime { get; set; }
    public bool IsDirectory { get; private init; }

    public static Entry FromBytes(string name, byte[] content) {
      return new Entry {
        Name = name,
        Content = content,
        Size = content.Length
      };
    }

    public static Entry Directory(string name) {
      return new Entry {
        Name = name,
        Size = 0,
        IsDirectory = true
      };
    }

    public static Entry FromFile(string name, string path, long size) {
      return new Entry {
        Name = name,
        Path = path,
        Size = size
      };
    }
  }
}