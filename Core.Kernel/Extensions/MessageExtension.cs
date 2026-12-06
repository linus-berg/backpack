// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using Core.Kernel.Messages;
using Core.Kernel.Models;
using MassTransit;

namespace Core.Kernel.Extensions;

/// <summary>
///   Provides extension methods for <see cref="ConsumeContext" /> to simplify message sending and processing.
/// </summary>
public static class MessageExtension {
  /// <summary>
  ///   Sends a collection request for an artifact at a specific location.
  /// </summary>
  /// <param name="ctx">The consume context.</param>
  /// <param name="location">The location of the artifact.</param>
  /// <param name="processor">The name of the processor module.</param>
  /// <param name="storage_path">
  ///   Where to store the file within the module, or null for the path
  ///   derived from <paramref name="location" />.
  /// </param>
  /// <returns>A task representing the asynchronous operation.</returns>
  public static async Task Collect(this ConsumeContext ctx, string location,
                                   string processor,
                                   string? storage_path = null) {
    ArtifactCollectRequest request = new() {
      location = location,
      module = processor,
      storage_path = storage_path
    };
    await ctx.Send(
      new Uri($"queue:{request.GetCollectorModule()}"),
      request
    );
  }

  /// <summary>
  ///   Sends a reply to the gateway indicating that an artifact has been processed.
  /// </summary>
  /// <param name="context">The consume context for the process request.</param>
  /// <param name="artifact">The processed artifact.</param>
  /// <returns>A task representing the asynchronous operation.</returns>
  public static async Task ProcessorReply(
    this ConsumeContext<ArtifactProcessRequest> context,
    Artifact artifact) {
    await context.Send(
      Endpoints.S_GATEWAY_INGEST_PROCESSED,
      new ArtifactProcessedRequest {
        context = context.Message.ctx,
        artifact = artifact
      }
    );
  }
}