// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using Core.Kernel;
using Core.Kernel.Extensions;
using Core.Kernel.Messages;
using Library.Skopeo;
using MassTransit;

namespace Collector.Container;

/// <summary>
///   Consumer for artifact collection requests.
/// </summary>
public class Consumer : ICollector {
  private readonly ILogger<Consumer> logger_;
  private readonly SkopeoClient skopeo_;

  /// <summary>
  ///   Initializes a new instance of the <see cref="Consumer" /> class.
  /// </summary>
  /// <param name="skopeo">The Skopeo client.</param>
  /// <param name="logger">The logger.</param>
  public Consumer(SkopeoClient skopeo, ILogger<Consumer> logger) {
    skopeo_ = skopeo;
    logger_ = logger;
  }

  /// <inheritdoc />
  public async Task Consume(ConsumeContext<ArtifactCollectRequest> context) {
    ArtifactCollectRequest request = context.Message;
    logger_.WarnIfStoragePathIgnored(request);
    /* Collect if missing manifest or layers */

    SkopeoManifest? manifest = await skopeo_.ImageExists(request.location);
    if (manifest != null) {
      return;
    }

    await skopeo_.CopyToRegistry(request.location);
  }
}