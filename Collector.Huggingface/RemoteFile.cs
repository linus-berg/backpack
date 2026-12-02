using System.Net;
using Collector.Kernel;
using Collector.Kernel.Storage;

namespace Collector.Huggingface;

/// <summary>
///   Represents a remote file accessible via HuggingFace protocol.
/// </summary>
public class RemoteFile {
  /// <summary>
  ///   What <see cref="Get" /> did with the file.
  /// </summary>
  public enum Outcome {
    /// <summary>
    ///   Downloaded and stored: the key was empty, or held other content.
    /// </summary>
    STORED,

    /// <summary>
    ///   The stored object already has the remote ETag; nothing was downloaded.
    /// </summary>
    UP_TO_DATE,

    /// <summary>
    ///   Hugging Face answered the HEAD or GET with an error; nothing stored.
    /// </summary>
    NOT_AVAILABLE,

    /// <summary>
    ///   The location's path doesn't start with its model id, so it names no
    ///   file of that model; nothing was requested.
    /// </summary>
    INVALID_LOCATION
  }

  private const string C_HF_RESOLVE_URL_ =
    "https://huggingface.co/{0}/resolve/{1}/{2}";

  private readonly HttpClient client_;
  private readonly FileSystem fs_;
  private readonly string url_;

  /// <summary>
  ///   Initializes a new instance of the <see cref="RemoteFile" /> class.
  /// </summary>
  /// <param name="client">The HTTP client to use for requests.</param>
  /// <param name="url">The URL of the remote file.</param>
  /// <param name="fs">The file system.</param>
  public RemoteFile(HttpClient client, string url, FileSystem fs) {
    client_ = client;
    url_ = url;
    fs_ = fs;
  }

  /// <summary>
  ///   Fetches the remote file and saves it to the specified path.
  /// </summary>
  /// <param name="path">The path where the file should be saved.</param>
  /// <param name="token">The cancellation token.</param>
  /// <returns>What was done with the file.</returns>
  public async Task<Outcome> Get(string path, CancellationToken token = default) {
    Uri uri = new(url_);
    string revision = GetQueryParam(uri, "revision") ?? "main";
    string model_id = GetQueryParam(uri, "modelId") ?? GetModelIdFallback(uri);
    string? filename = GetFilename(uri, model_id);
    if (filename == null) {
      return Outcome.INVALID_LOCATION;
    }

    string hf_url = string.Format(C_HF_RESOLVE_URL_, model_id, revision, filename);

    // 1. Get remote ETAG using HEAD request
    using HttpRequestMessage head_request = new(HttpMethod.Head, hf_url);
    using HttpResponseMessage head_response =
      await client_.SendAsync(head_request, token);

    if (!head_response.IsSuccessStatusCode) {
      return Outcome.NOT_AVAILABLE;
    }

    string? remote_etag = head_response.Headers.ETag?.Tag?.Trim('"');
    if (string.IsNullOrEmpty(remote_etag)) {
      // Fallback or handle missing ETAG
      // For HF, ETAG is usually present.
      remote_etag = head_response.Headers.GetValues("x-linked-etag")
                               .FirstOrDefault();
    }

    // 2. Check local ETAG from S3 metadata
    FileSpec? local_info = await fs_.GetFileInfo(path);
    if (local_info != null && !string.IsNullOrEmpty(remote_etag)) {
      if (local_info.metadata.TryGetValue("x-hf-etag", out string? hf_etag) && 
          hf_etag == remote_etag) {
        return Outcome.UP_TO_DATE;
      }
    }

    // 3. Download if different
    using HttpResponseMessage response =
      await client_.GetAsync(
        hf_url,
        HttpCompletionOption.ResponseHeadersRead,
        token
      );
    if (!response.IsSuccessStatusCode) {
      return Outcome.NOT_AVAILABLE;
    }

    /* Nothing is deleted on failure. PutFile buffers the whole body before it
       uploads and an S3 put is all or nothing, so a failed collect never leaves
       a partial object at path. Whatever is there is either the previous good
       revision or a concurrent collect's finished upload. */
    Stream body = await response.Content.ReadAsStreamAsync(token);

    // Store the HF ETAG in metadata
    Dictionary<string, string> metadata = new();
    if (!string.IsNullOrEmpty(remote_etag)) {
      metadata["X-HF-ETag"] = remote_etag;
    }

    bool result = await fs_.PutFile(path, body, metadata);

    if (!result) {
      throw new HttpRequestException($"{hf_url} failed to collect.");
    }

    return Outcome.STORED;
  }

  private string? GetQueryParam(Uri uri, string name) {
    string query = uri.Query;
    if (string.IsNullOrEmpty(query)) return null;

    string pattern = $"{name}=";
    int index = query.IndexOf(pattern, StringComparison.Ordinal);
    if (index < 0) return null;

    string value = query.Substring(index + pattern.Length);
    int ampersand_index = value.IndexOf('&');
    if (ampersand_index >= 0) {
      value = value.Substring(0, ampersand_index);
    }

    return Uri.UnescapeDataString(value);
  }

  /// <summary>
  ///   The file's path in the repository: the location's host and path
  ///   without the model id, e.g. <c>1_Pooling/config.json</c> for
  ///   <c>hf://BAAI/bge-small-en-v1.5/1_Pooling/config.json?modelId=BAAI/bge-small-en-v1.5</c>.
  ///   .NET lower-cases the host (the organisation, <c>baai</c>) but keeps the
  ///   case of the path, so the model id is matched ignoring case.
  /// </summary>
  /// <param name="uri">The location.</param>
  /// <param name="model_id">The model id, e.g. <c>BAAI/bge-small-en-v1.5</c>.</param>
  /// <returns>
  ///   Null when the location doesn't start with the model id. Guessing the
  ///   file then (e.g. by its name alone) would fetch, and store, another
  ///   file of the model.
  /// </returns>
  private static string? GetFilename(Uri uri, string model_id) {
    string combined = $"{uri.Host}{uri.LocalPath}";
    string prefix = $"{model_id.TrimEnd('/')}/";
    if (!combined.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
        combined.Length == prefix.Length) {
      return null;
    }

    return combined.Substring(prefix.Length);
  }

  private string GetModelIdFallback(Uri uri) {
    string host = uri.Host;
    string local_path = uri.LocalPath.TrimStart('/');
    int first_slash = local_path.IndexOf('/');
    if (first_slash < 0) {
      return host;
    }

    // Default to org/repo if available
    return $"{host}/{local_path.Substring(0, first_slash)}";
  }
}
