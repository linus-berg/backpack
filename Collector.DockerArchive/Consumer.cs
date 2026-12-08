// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using Core.Kernel;
using Core.Kernel.Extensions;
using Core.Kernel.Messages;
using MassTransit;
using Polly;
using Polly.Registry;

namespace Collector.DockerArchive;

/// <summary>
///   Consumer for docker archive collection requests.
/// </summary>
public class Consumer : ICollector {
  private readonly Docker docker_;
  private readonly ILogger<Consumer> logger_;
  private readonly ResiliencePipeline<bool> pipeline_;

  /// <summary>
  ///   Initializes a new instance of the <see cref="Consumer" /> class.
  /// </summary>
  /// <param name="docker">The docker collector.</param>
  /// <param name="polly">The resilience pipeline provider.</param>
  /// <param name="logger">The logger.</param>
  public Consumer(Docker docker, ResiliencePipelineProvider<string> polly,
                  ILogger<Consumer> logger) {
    pipeline_ = polly.GetPipeline<bool>("skopeo-retry");
    docker_ = docker;
    logger_ = logger;
  }

  /// <inheritdoc />
  public async Task Consume(ConsumeContext<ArtifactCollectRequest> context) {
    ArtifactCollectRequest request = context.Message;
    logger_.WarnIfStoragePathIgnored(request);
    /* An archive that is already stored is only copied again with force,
       which only Force collect on a direct-collect artifact sends, so
       scheduled re-tracks and validations make no registry requests for
       it. The token stops skopeo when MassTransit's consumer timeout
       expires. */
    ArchiveRequest archive = new(
      request.location,
      request.force,
      context.GetRetryAttempt() > 0 || context.GetRedeliveryCount() > 0 ||
      context.ReceiveContext.Redelivered
    );
    await pipeline_.ExecuteAsync(
      async (state, token) => await docker_.GetArchive(state, token),
      archive,
      context.CancellationToken
    );
  }
}