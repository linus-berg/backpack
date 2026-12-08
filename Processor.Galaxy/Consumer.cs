// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using Core.Kernel;
using Core.Kernel.Extensions;
using Core.Kernel.Messages;
using Core.Kernel.Models;
using MassTransit;

namespace Processor.Galaxy;

/// <summary>
///   Consumer for Ansible Galaxy processing and preview requests.
/// </summary>
public class Consumer : IProcessor {
  private readonly IGalaxy galaxy_;

  /// <summary>
  ///   Initializes a new instance of the <see cref="Consumer" /> class.
  /// </summary>
  /// <param name="galaxy">The Galaxy processor.</param>
  public Consumer(IGalaxy galaxy) {
    galaxy_ = galaxy;
  }

  /// <inheritdoc />
  public async Task Consume(ConsumeContext<ArtifactProcessRequest> context) {
    Artifact artifact = context.Message.artifact;
    await galaxy_.ProcessArtifact(artifact, context.CancellationToken);
    await context.ProcessorReply(artifact);
  }

  /* Answers the GUI's preview (queue processor-galaxy-preview) for an
     artifact that isn't stored: every version, with the tarball and
     dependencies of the newest one. */
  /// <inheritdoc />
  public async Task Consume(ConsumeContext<ArtifactPreviewRequest> context) {
    Artifact artifact = new() {
      id = context.Message.id,
      processor = context.Message.processor,
      filter = string.Empty,
      config = context.Message.config
    };
    try {
      await galaxy_.PreviewArtifact(artifact, context.CancellationToken);
      await context.RespondAsync(
        new ArtifactPreviewResponse {
          artifact = artifact
        }
      );
    } catch (Exception e) {
      await context.RespondAsync(
        new ArtifactPreviewResponse {
          error = e.Message
        }
      );
    }
  }
}
