// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using Microsoft.Extensions.Logging;

namespace Collector.Kernel.Storage;

/// <summary>
///   The bucket the collectors write to, on AWS S3 or any S3-compatible server
///   (SeaweedFS, MinIO, Ceph, ...). Every key passes through
///   <see cref="NormalizePath" />. A key that doesn't exist is answered with
///   false or null; every other failure is thrown, for
///   <see cref="FileSystem" /> to retry.
/// </summary>
public sealed class S3Storage : IDisposable {
  private const string C_METADATA_PREFIX_ = "x-amz-meta-";
  private const string C_DEFAULT_REGION_ = "us-east-1";

  private readonly bool auto_create_bucket_;
  private readonly SemaphoreSlim bucket_lock_ = new(1, 1);
  private readonly AmazonS3Client client_;
  private readonly ILogger<S3Storage> logger_;
  private readonly string region_;
  private readonly TransferUtility transfer_;
  private volatile bool bucket_checked_;

  /// <summary>
  ///   Initializes a new instance of the <see cref="S3Storage" /> class.
  /// </summary>
  /// <param name="options">Where to connect to.</param>
  /// <param name="logger">The logger.</param>
  public S3Storage(S3StorageOptions options, ILogger<S3Storage> logger) {
    ArgumentNullException.ThrowIfNull(options);
    logger_ = logger;
    bucket = options.bucket;
    region_ = options.region;
    auto_create_bucket_ = options.auto_create_bucket;
    client_ = CreateClient(options);
    transfer_ = new TransferUtility(client_);
  }

  /// <summary>
  ///   The bucket this storage writes to.
  /// </summary>
  public string bucket { get; }

  /// <inheritdoc />
  public void Dispose() {
    transfer_.Dispose();
    client_.Dispose();
    bucket_lock_.Dispose();
  }

  /// <summary>
  ///   Asks S3 whether the bucket exists, without creating it. Throws when S3
  ///   is unreachable or rejects the credentials.
  /// </summary>
  /// <param name="token">Cancels the request.</param>
  /// <returns>True when the bucket exists.</returns>
  public async Task<bool> BucketExistsAsync(CancellationToken token = default) {
    try {
      await client_.HeadBucketAsync(
        new HeadBucketRequest {
          BucketName = bucket
        },
        token
      );
      return true;
    } catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound) {
      return false;
    }
  }

  /// <summary>
  ///   Checks whether an object exists at the key.
  /// </summary>
  /// <param name="path">The key.</param>
  /// <param name="token">Cancels the request.</param>
  /// <returns>False when the key or the bucket doesn't exist.</returns>
  public async Task<bool> ExistsAsync(string path,
                                      CancellationToken token = default) {
    return await GetFileInfoAsync(path, token) != null;
  }

  /// <summary>
  ///   Describes the object at the key.
  /// </summary>
  /// <param name="path">The key.</param>
  /// <param name="token">Cancels the request.</param>
  /// <returns>Null when the key or the bucket doesn't exist.</returns>
  public async Task<FileSpec?> GetFileInfoAsync(string path,
                                                CancellationToken token =
                                                  default) {
    ArgumentException.ThrowIfNullOrEmpty(path);
    await EnsureBucketExists(token);

    string key = NormalizePath(path);
    GetObjectMetadataResponse response;
    try {
      response = await client_.GetObjectMetadataAsync(bucket, key, token);
    } catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound) {
      return null;
    }

    Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase);
    foreach (string name in response.Metadata.Keys) {
      string short_name = name.StartsWith(
                            C_METADATA_PREFIX_,
                            StringComparison.OrdinalIgnoreCase
                          )
                            ? name.Substring(C_METADATA_PREFIX_.Length)
                            : name;
      metadata[short_name] = response.Metadata[name];
    }

    return new FileSpec {
      path = key,
      size = response.ContentLength,
      modified = response.LastModified?.ToUniversalTime() ?? default,
      etag = response.ETag?.Trim('"'),
      metadata = metadata
    };
  }

  /// <summary>
  ///   Stores the stream's content at the key, replacing what is there. The
  ///   object appears only once the whole content is stored.
  /// </summary>
  /// <param name="path">The key.</param>
  /// <param name="stream">
  ///   The content. Has to be seekable: it is rewound first, so that a retried
  ///   call sends all of it again. The caller keeps ownership of it.
  /// </param>
  /// <param name="metadata">
  ///   User metadata to store with the object, e.g. <c>X-HF-ETag</c>; stored as
  ///   <c>x-amz-meta-x-hf-etag</c> and read back by
  ///   <see cref="GetFileInfoAsync" /> as <c>x-hf-etag</c>.
  /// </param>
  /// <param name="token">Cancels the upload.</param>
  /// <returns>True; failures are thrown.</returns>
  public async Task<bool> SaveFileAsync(string path, Stream stream,
                                        IDictionary<string, string>? metadata =
                                          null,
                                        CancellationToken token = default) {
    ArgumentException.ThrowIfNullOrEmpty(path);
    ArgumentNullException.ThrowIfNull(stream);
    if (!stream.CanSeek) {
      throw new ArgumentException(
        "The stream has to be seekable, so that a failed upload can be retried.",
        nameof(stream)
      );
    }

    await EnsureBucketExists(token);

    string key = NormalizePath(path);
    logger_.LogTrace("Saving {Path}", key);

    stream.Seek(0, SeekOrigin.Begin);
    TransferUtilityUploadRequest request = new() {
      BucketName = bucket,
      Key = key,
      InputStream = stream,
      AutoCloseStream = false,
      ContentType = "application/octet-stream"
    };
    foreach ((string name, string value) in
             metadata ?? new Dictionary<string, string>()) {
      request.Metadata.Add(name, value);
    }

    /* Large content goes up as a multipart upload. Its metadata belongs on the
       request that starts it, never on the parts, which AWS S3 rejects with
       "Metadata cannot be specified in this context". */
    await transfer_.UploadAsync(request, token);
    return true;
  }

  /// <summary>
  ///   Normalizes the path by replacing backslashes with forward slashes.
  ///   Every key written to or read from the bucket passes through here, so
  ///   callers that need to record a key have to normalize it the same way.
  /// </summary>
  /// <param name="path">The path to normalize.</param>
  /// <returns>The normalized path.</returns>
  public static string NormalizePath(string path) {
    return path.Replace('\\', '/');
  }

  /// <summary>
  ///   Creates the bucket if it doesn't exist yet, once per process.
  /// </summary>
  /// <param name="token">Cancels the requests.</param>
  private async Task EnsureBucketExists(CancellationToken token) {
    if (!auto_create_bucket_ || bucket_checked_) {
      return;
    }

    /* One check at a time: concurrent requests on a fresh install would
       otherwise all try to create the bucket, and all but one fail. */
    await bucket_lock_.WaitAsync(token);
    try {
      if (bucket_checked_) {
        return;
      }

      if (!await BucketExistsAsync(token)) {
        logger_.LogInformation("Creating {Bucket}", bucket);
        try {
          await client_.PutBucketAsync(CreateBucketRequest(), token);
          logger_.LogInformation("Created {Bucket}", bucket);
        } catch (AmazonS3Exception) {
          /* Another replica may have created it in the meantime ("already
             owned by you"); anything else is a real failure. */
          if (!await BucketExistsAsync(token)) {
            throw;
          }

          logger_.LogInformation(
            "{Bucket} was created by another replica",
            bucket
          );
        }
      }

      bucket_checked_ = true;
    } finally {
      bucket_lock_.Release();
    }
  }

  /// <summary>
  ///   Asks for the bucket in the configured region. AWS creates a bucket in
  ///   us-east-1 unless it is told otherwise, wherever the request is sent.
  /// </summary>
  private PutBucketRequest CreateBucketRequest() {
    PutBucketRequest request = new() {
      BucketName = bucket
    };
    if (!string.IsNullOrEmpty(region_) && region_ != C_DEFAULT_REGION_) {
      request.BucketRegionName = region_;
    }

    return request;
  }

  /// <summary>
  ///   Creates the S3 client for the endpoint, credentials and region.
  /// </summary>
  /// <param name="options">Where to connect to.</param>
  /// <returns>The client.</returns>
  private static AmazonS3Client CreateClient(S3StorageOptions options) {
    bool has_scheme =
      options.endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
      options.endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
    Uri service_url = new(has_scheme ? options.endpoint : $"http://{options.endpoint}");
    bool is_aws = service_url.Host.EndsWith(
      ".amazonaws.com",
      StringComparison.OrdinalIgnoreCase
    );

    AmazonS3Config config = new() {
      ServiceURL = service_url.ToString(),
      /* Bucket names in the host name (bucket.host) need a DNS name per
         bucket, which self-hosted servers rarely have. AWS takes both. */
      ForcePathStyle = !is_aws
    };
    if (!string.IsNullOrEmpty(options.region)) {
      config.AuthenticationRegion = options.region;
    } else if (!is_aws) {
      /* AWS endpoints name their region in the host; other servers accept
         whatever region a request is signed for. */
      config.AuthenticationRegion = C_DEFAULT_REGION_;
    }

    if (options.tracing) {
      config.HttpClientFactory = new TracingHttpClientFactory();
    }

    AWSCredentials credentials =
      string.IsNullOrEmpty(options.session_token)
        ? new BasicAWSCredentials(options.access_key, options.secret_key)
        : new SessionAWSCredentials(
          options.access_key,
          options.secret_key,
          options.session_token
        );
    return new AmazonS3Client(credentials, config);
  }

  /// <summary>
  ///   Gives the S3 client an HTTP client that prints every request.
  /// </summary>
  private sealed class TracingHttpClientFactory : HttpClientFactory {
    public override HttpClient CreateHttpClient(IClientConfig client_config) {
      return new HttpClient(new TracingHandler());
    }
  }

  /// <summary>
  ///   Prints each request with its headers (except the signature) and the
  ///   response status, plus the response body when S3 answers with an error.
  /// </summary>
  private sealed class TracingHandler : DelegatingHandler {
    public TracingHandler() : base(new HttpClientHandler()) {
    }

    protected override async Task<HttpResponseMessage> SendAsync(
      HttpRequestMessage request,
      CancellationToken token) {
      HttpResponseMessage response = await base.SendAsync(request, token);
      Console.WriteLine(
        $"{request.Method} {request.RequestUri} --> {(int)response.StatusCode}"
      );
      foreach ((string name, IEnumerable<string> values) in request.Headers) {
        if (name != "Authorization") {
          Console.WriteLine($"  {name}: {string.Join(", ", values)}");
        }
      }

      if (!response.IsSuccessStatusCode) {
        await response.Content.LoadIntoBufferAsync();
        Console.WriteLine(await response.Content.ReadAsStringAsync(token));
      }

      return response;
    }
  }
}
