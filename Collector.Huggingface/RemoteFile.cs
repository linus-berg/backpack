using System.Net;
using System.Net.Sockets;
using Collector.Kernel;
using Collector.Kernel.Storage;
using Core.Kernel.Exceptions;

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
    ///   Hugging Face refused the file with an answer that won't change by
    ///   retrying (4xx, e.g. 401 for a gated model); nothing stored.
    /// </summary>
    NOT_AVAILABLE,

    /// <summary>
    ///   The location's path doesn't start with its model id, so it names no
    ///   file of that model; nothing was requested.
    /// </summary>
    INVALID_LOCATION
  }

  /// <summary>
  ///   How long a download may go without receiving any data before it is
  ///   abandoned (and retried).
  /// </summary>
  public static readonly TimeSpan S_DEFAULT_READ_TIMEOUT = TimeSpan.FromMinutes(2);

  private const string C_HF_RESOLVE_URL_ =
    "https://huggingface.co/{0}/resolve/{1}/{2}";

  private readonly HttpClient client_;
  private readonly FileSystem fs_;
  private readonly TimeSpan read_timeout_;
  private readonly string url_;

  /// <summary>
  ///   Initializes a new instance of the <see cref="RemoteFile" /> class.
  /// </summary>
  /// <param name="client">The HTTP client to use for requests.</param>
  /// <param name="url">The URL of the remote file.</param>
  /// <param name="fs">The file system.</param>
  /// <param name="read_timeout">
  ///   How long the download may go without data; defaults to
  ///   <see cref="S_DEFAULT_READ_TIMEOUT" />.
  /// </param>
  public RemoteFile(HttpClient client, string url, FileSystem fs,
                    TimeSpan? read_timeout = null) {
    client_ = client;
    url_ = url;
    fs_ = fs;
    read_timeout_ = read_timeout ?? S_DEFAULT_READ_TIMEOUT;
  }

  /// <summary>
  ///   Fetches the remote file and stores it at <paramref name="path" />,
  ///   unless the stored object already has its ETag. Failures that may pass
  ///   are thrown, so the request is retried; a refusal that won't change is
  ///   returned.
  /// </summary>
  /// <param name="path">The storage key.</param>
  /// <param name="token">The cancellation token.</param>
  /// <returns>
  ///   What was done with the file, the status of the refusal for
  ///   <see cref="Outcome.NOT_AVAILABLE" />, and the size Hugging Face
  ///   announced for a stored file.
  /// </returns>
  /// <exception cref="ArtifactRateLimitedException">
  ///   HTTP 429, or 503 with Retry-After: retried later by delayed redelivery
  ///   only.
  /// </exception>
  /// <exception cref="ArtifactUpstreamException">
  ///   A network, DNS, TLS or proxy error, HTTP 425 or 5xx, or a body that
  ///   ended early: retried.
  /// </exception>
  /// <exception cref="ArtifactTimeoutException">
  ///   No response in time, HTTP 408, or no data for the read timeout in the
  ///   middle of the body: retried.
  /// </exception>
  /// <exception cref="ArtifactStorageException">
  ///   S3 or the temp disk failed (from <see cref="FileSystem" />).
  /// </exception>
  public async Task<Result> Get(string path, CancellationToken token = default) {
    Uri uri = new(url_);
    string revision = GetQueryParam(uri, "revision") ?? "main";
    string model_id = GetQueryParam(uri, "modelId") ?? GetModelIdFallback(uri);
    string? filename = GetFilename(uri, model_id);
    if (filename == null) {
      return new Result(Outcome.INVALID_LOCATION);
    }

    string hf_url = string.Format(C_HF_RESOLVE_URL_, model_id, revision, filename);

    /* 1. The remote ETag, from a HEAD request. */
    string? remote_etag;
    using (HttpResponseMessage head =
           await Send(HttpMethod.Head, hf_url, token)) {
      if (!head.IsSuccessStatusCode) {
        ThrowIfTransient(hf_url, head);
        return new Result(Outcome.NOT_AVAILABLE, head.StatusCode);
      }

      remote_etag = GetETag(head);
    }

    /* 2. Skip the download if the stored object has that ETag. Without one
          there is nothing to compare, so the file is downloaded. */
    if (remote_etag != null) {
      FileSpec? local_info = await fs_.GetFileInfo(path);
      if (local_info != null &&
          local_info.metadata.TryGetValue("x-hf-etag", out string? hf_etag) &&
          hf_etag == remote_etag) {
        return new Result(Outcome.UP_TO_DATE);
      }
    }

    /* 3. Download it, with the ETag as metadata. */
    using HttpResponseMessage response =
      await Send(HttpMethod.Get, hf_url, token);
    if (!response.IsSuccessStatusCode) {
      ThrowIfTransient(hf_url, response);
      return new Result(Outcome.NOT_AVAILABLE, response.StatusCode);
    }

    Dictionary<string, string> metadata = new();
    if (remote_etag != null) {
      metadata["X-HF-ETag"] = remote_etag;
    }

    try {
      /* Nothing is deleted on failure. PutFile buffers the whole body before
         it uploads and an S3 put is all or nothing, so a failed collect never
         leaves a partial object at path. Whatever is there is either the
         previous good revision or a concurrent collect's finished upload. */
      await using ReadTimeoutStream body = new(
        await response.Content.ReadAsStreamAsync(token),
        read_timeout_,
        token
      );
      await fs_.PutFile(path, body, metadata);
    } catch (OperationCanceledException) when (token.IsCancellationRequested) {
      throw;
    } catch (TimeoutException e) {
      throw new ArtifactTimeoutException(
        $"{hf_url}: the download stalled ({e.Message}); retrying",
        e
      );
    } catch (TaskCanceledException e) {
      throw new ArtifactTimeoutException(
        $"{hf_url}: the download timed out; retrying",
        e
      );
    } catch (Exception e)
      when (e is IOException or HttpRequestException or SocketException) {
      /* FileSystem reports its own failures as ArtifactStorageException, so
         these come from reading the body. */
      throw new ArtifactUpstreamException(
        $"{hf_url}: the download ended early ({e.Message}); retrying",
        e
      );
    }

    return new Result(
      Outcome.STORED,
      response.StatusCode,
      response.Content.Headers.ContentLength
    );
  }

  /// <summary>
  ///   Sends a request and returns once the headers have arrived. Network
  ///   errors and a missing answer are thrown as retryable.
  /// </summary>
  private async Task<HttpResponseMessage> Send(HttpMethod method, string url,
                                               CancellationToken token) {
    using HttpRequestMessage request = new(method, url);
    try {
      return await client_.SendAsync(
               request,
               HttpCompletionOption.ResponseHeadersRead,
               token
             );
    } catch (OperationCanceledException) when (token.IsCancellationRequested) {
      throw;
    } catch (TaskCanceledException e) {
      throw new ArtifactTimeoutException(
        $"{method} {url}: no response within {client_.Timeout.TotalSeconds:N0} s; retrying",
        e
      );
    } catch (HttpRequestException e) {
      /* DNS, connection, TLS and proxy errors. */
      throw new ArtifactUpstreamException(
        $"{method} {url}: {e.Message}; retrying",
        e
      );
    }
  }

  /// <summary>
  ///   Throws for an error answer that may pass: rate limiting, 408, 425 and
  ///   5xx. Anything else (401, 403, 404, ...) is left to the caller.
  /// </summary>
  private static void ThrowIfTransient(string url, HttpResponseMessage response) {
    int status = (int)response.StatusCode;
    string answer = $"{url} answered {status} {response.ReasonPhrase}";
    if (response.StatusCode == HttpStatusCode.TooManyRequests ||
        (response.StatusCode == HttpStatusCode.ServiceUnavailable &&
         response.Headers.RetryAfter != null)) {
      throw new ArtifactRateLimitedException(
        $"{answer}{RetryAfter(response)}; retrying later"
      );
    }

    if (status == 408) {
      throw new ArtifactTimeoutException($"{answer}; retrying");
    }

    if (status == 425 || status >= 500) {
      throw new ArtifactUpstreamException($"{answer}; retrying");
    }
  }

  private static string RetryAfter(HttpResponseMessage response) {
    TimeSpan? delay = response.Headers.RetryAfter?.Delta ??
                      response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow;
    return delay is { } d && d > TimeSpan.Zero
             ? $" (Retry-After: {Math.Ceiling(d.TotalSeconds):N0} s)"
             : "";
  }

  /// <summary>
  ///   The file's ETag: the <c>ETag</c> header, or <c>X-Linked-Etag</c> when
  ///   there is none, without quotes. Null when neither is present.
  /// </summary>
  private static string? GetETag(HttpResponseMessage head) {
    string? etag = head.Headers.ETag?.Tag?.Trim('"');
    if (string.IsNullOrEmpty(etag) &&
        head.Headers.TryGetValues("X-Linked-Etag", out IEnumerable<string>? linked)) {
      etag = linked.FirstOrDefault()?.Trim('"');
    }

    return string.IsNullOrEmpty(etag) ? null : etag;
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

  /// <summary>
  ///   What <see cref="Get" /> did with the file.
  /// </summary>
  /// <param name="outcome">What was done.</param>
  /// <param name="status">
  ///   Hugging Face's answer: the refusal for
  ///   <see cref="Outcome.NOT_AVAILABLE" />, the download's for
  ///   <see cref="Outcome.STORED" />.
  /// </param>
  /// <param name="size">The size Hugging Face announced for a stored file.</param>
  public sealed record Result(Outcome outcome,
                              HttpStatusCode? status = null,
                              long? size = null);
}
