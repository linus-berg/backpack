// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Diagnostics;
using System.Net;
using Collector.Kernel;
using Core.Kernel;
using Core.Kernel.Exceptions;
using Core.Kernel.Messages;
using MassTransit;

namespace Collector.Huggingface;

/// <summary>
///   Consumer for Hugging Face file collection requests (<c>hf://</c>). Every
///   outcome is logged: failures that may pass are thrown as an
///   <see cref="Core.Kernel.Exceptions.ArtifactTransientException" /> so the
///   request is retried; refusals that won't change (401, 403, 404, ...) are
///   logged as warnings and the request ends.
/// </summary>
public class Consumer : ICollector {
  private readonly bool delta_;
  private readonly FileSystem fs_;
  private readonly IHttpClientFactory http_client_factory_;
  private readonly ILogger<Consumer> logger_;

  /// <summary>
  ///   Initializes a new instance of the <see cref="Consumer" /> class.
  /// </summary>
  /// <param name="fs">The file system.</param>
  /// <param name="http_client_factory">The HTTP client factory.</param>
  /// <param name="logger">The logger.</param>
  public Consumer(FileSystem fs, IHttpClientFactory http_client_factory,
                  ILogger<Consumer> logger) {
    fs_ = fs;
    http_client_factory_ = http_client_factory;
    logger_ = logger;
    delta_ =
      Configuration.GetBackpackVariable(
        CoreVariables.BP_COLLECTOR_HTTP_DELTA
      ) ==
      "true";
  }

  /// <inheritdoc />
  public async Task Consume(ConsumeContext<ArtifactCollectRequest> context) {
    string location = context.Message.location;
    string module = context.Message.module;
    
    // We parse the URI to build the correct S3 path: <org>/<model>/<filepath>
    // Example: hf://moonshotai/Kimi-K2.7-Code/figures/kimi-logo.png?modelId=moonshotai/Kimi-K2.7-Code
    // Should result in: moonshotai/Kimi-K2.7-Code/figures/kimi-logo.png
    
    Uri uri = new(location);
    
    // The final S3 path: <module>/<modelId>/<filename>, or
    // <module>/<storage_path> when the file has a storage path override.
    string? storage_path = context.Message.storage_path;
    string fp;
    try {
      fp = StoragePath.IsSet(storage_path)
             ? fs_.GetArtifactPath(module, location, storage_path)
             : Path.Join(module, uri.Host, uri.LocalPath);
    } catch (InvalidStoragePathException e) {
      logger_.LogWarning(
        "Not collected: {Location} has an invalid storage path. {Error}",
        location,
        e.Message
      );
      return;
    }

    // The HuggingFace collector always performs an ETAG check via RemoteFile.Get.
    // It only downloads the file if the remote ETAG differs from the local one.
    using HttpClient client =
      http_client_factory_.CreateClient("fetch-client");
    RemoteFile rf = new(client, location, fs_);
    Stopwatch clock = Stopwatch.StartNew();
    RemoteFile.Result result = await rf.Get(fp, context.CancellationToken);
    switch (result.outcome) {
      case RemoteFile.Outcome.INVALID_LOCATION:
        logger_.LogError(
          "Not collected: {Location} names no file of the model in its modelId",
          location
        );
        return;
      case RemoteFile.Outcome.NOT_AVAILABLE:
        logger_.LogWarning(
          "Not collected: {Location} answered {Status} {StatusCode}{Hint}. Not retried",
          location,
          (int?)result.status,
          result.status,
          Hint(result.status)
        );
        return;
      case RemoteFile.Outcome.STORED:
        logger_.LogInformation(
          "Collected {Location} to {Path} ({Size} in {Elapsed} ms)",
          location,
          fp,
          result.size is { } size ? $"{size:N0} bytes" : "size unknown",
          clock.ElapsedMilliseconds
        );
        break;
      case RemoteFile.Outcome.UP_TO_DATE:
        logger_.LogDebug("Skipped {Location}: {Path} is up to date", location, fp);
        break;
    }

    if (delta_ && NeedsDeltaLink(result.outcome, context)) {
      /* The storage pipeline retries the upload, so the artifact should be in
         place by now. It is confirmed anyway, because a link to a key that is
         not in the bucket is worse than no link at all.

         fp is also handed to CreateDeltaLink explicitly: it is derived here
         rather than by FileSystem.GetArtifactPath, and deriving the target a
         second time would record a path this collector never wrote to. */
      if (!await fs_.Exists(fp)) {
        logger_.LogError(
          "Collected {Location} but {Path} is not in the bucket; not linking",
          location,
          fp
        );
      } else if (!await fs_.CreateDeltaLink(
                   module,
                   location,
                   fp,
                   storage_path
                 )) {
        logger_.LogError(
          "Collected {Location} but failed to record the delta link for {Path}",
          location,
          fp
        );
      }
    }
  }

  /// <summary>
  ///   What to do about a refusal, for the statuses that have a usual cause.
  /// </summary>
  private static string Hint(HttpStatusCode? status) {
    bool has_token =
      !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BP_HF_TOKEN"));
    return status switch {
      HttpStatusCode.Unauthorized when has_token =>
        ": BP_HF_TOKEN was refused; check that it is valid",
      HttpStatusCode.Unauthorized =>
        ": the model is gated or private, and BP_HF_TOKEN is not set",
      HttpStatusCode.Forbidden =>
        ": the token's account has no access; accept the model's terms on huggingface.co, or check the token's permissions",
      HttpStatusCode.NotFound => ": the file or the revision doesn't exist",
      _ => ""
    };
  }

  /// <summary>
  ///   Whether the file gets a delta link. Only a downloaded file does, so
  ///   that a transfer carries what changed rather than the whole model again
  ///   after every new commit or validation. A file found up to date is linked
  ///   only when this message is being handled again (a retry, a redelivery,
  ///   or RabbitMQ delivering it once more after a restart): the attempt that
  ///   stored the file may have failed before it wrote the link, and without
  ///   one the file would never be transferred.
  /// </summary>
  /// <param name="outcome">What was done with the file.</param>
  /// <param name="context">The message being handled.</param>
  /// <returns>True when the file is to be linked.</returns>
  private static bool NeedsDeltaLink(RemoteFile.Outcome outcome,
                                     ConsumeContext context) {
    return outcome switch {
      RemoteFile.Outcome.STORED => true,
      RemoteFile.Outcome.UP_TO_DATE => context.GetRetryAttempt() > 0 ||
                                       context.GetRedeliveryCount() > 0 ||
                                       context.ReceiveContext.Redelivered,
      _ => false
    };
  }
}
