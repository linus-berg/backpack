// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Net;
using Core.Kernel.Exceptions;
using Core.Kernel.Models;
using Processor.HuggingFace.Models;
using RestSharp;

namespace Processor.HuggingFace;

/// <summary>
///   Logic for processing HuggingFace models from the hub.
/// </summary>
public class HuggingFace : IHuggingFace {
  private const string C_HUB_API_ = "https://huggingface.co/api/";

  private const string C_RESOLVE_URL_ =
    "https://huggingface.co/{0}/resolve/{1}/{2}";

  private readonly IRestClient client_;
  private readonly ILogger<HuggingFace> logger_;

  /// <summary>
  ///   Initializes a new instance of the <see cref="HuggingFace" /> class.
  /// </summary>
  /// <param name="logger">The logger instance.</param>
  /// <param name="client">The optional RestClient instance.</param>
  public HuggingFace(ILogger<HuggingFace> logger, IRestClient? client = null) {
    logger_ = logger;
    client_ = client ??
              new RestClient(
                new RestClientOptions(C_HUB_API_) {
                  Timeout = TimeSpan.FromSeconds(60)
                }
              );
  }

  /// <summary>
  ///   Processes the artifact to find HuggingFace model versions and files.
  /// </summary>
  /// <param name="artifact">The artifact to process.</param>
  /// <returns>A task that represents the process operation, containing the updated artifact.</returns>
  /// <exception cref="ArtifactMetadataException">
  ///   No public model has this id, or Hugging Face's answer can't be used.
  /// </exception>
  /// <exception cref="ArtifactTransientException">
  ///   Hugging Face is unreachable, slow, rate limiting or failing: retried.
  /// </exception>
  public async Task<Artifact> ProcessArtifact(Artifact artifact) {
    HuggingFaceModel metadata = await GetMetadata(artifact.id);
    ProcessArtifactVersions(artifact, metadata);
    return artifact;
  }

  private void ProcessArtifactVersions(Artifact artifact,
                                       HuggingFaceModel metadata) {
    /* HuggingFace models always replace the previous version. */
    artifact.versions.Clear();

    ArtifactVersion version = new() {
      version = metadata.sha
    };

    if (metadata.siblings != null) {
      foreach (HuggingFaceSibling sibling in metadata.siblings) {
        // Use the custom hf:// protocol to trigger the HuggingFace collector.
        // Format: hf://{modelId}/{filename}?revision={sha}&modelId={modelId}
        // We include modelId in query because the URI Host/Path split is ambiguous for nested files.
        string url =
          $"hf://{metadata.id}/{sibling.rfilename}?revision={metadata.sha}&modelId={metadata.id}";
        version.AddFile(sibling.rfilename, url);
      }
    }

    artifact.AddVersion(version);
  }

  /// <summary>
  ///   Looks the model up. RestSharp doesn't throw on HTTP errors, so every
  ///   answer is checked here: before, an unknown model, a rate limit or a
  ///   network failure all came back as a model without versions, and the
  ///   preview showed an empty model instead of the problem.
  /// </summary>
  private async Task<HuggingFaceModel> GetMetadata(string id) {
    RestRequest request = new($"models/{id}");
    RestResponse<HuggingFaceModel> response =
      await client_.ExecuteAsync<HuggingFaceModel>(request);
    int status = (int)response.StatusCode;
    if (status == 0) {
      /* No HTTP answer at all. */
      if (response.ResponseStatus == ResponseStatus.TimedOut) {
        throw new ArtifactTimeoutException(
          $"{id}: Hugging Face did not answer in time; retrying"
        );
      }

      throw new ArtifactUpstreamException(
        $"{id}: Hugging Face is unreachable ({response.ErrorMessage}); retrying",
        response.ErrorException
      );
    }

    if (response.StatusCode == HttpStatusCode.TooManyRequests ||
        (response.StatusCode == HttpStatusCode.ServiceUnavailable &&
         response.GetHeaderValue("Retry-After") != null)) {
      string? retry_after = response.GetHeaderValue("Retry-After");
      throw new ArtifactRateLimitedException(
        $"{id}: Hugging Face answered {status}" +
        (retry_after != null ? $" (Retry-After: {retry_after})" : "") +
        "; retrying later"
      );
    }

    if (status == 408) {
      throw new ArtifactTimeoutException(
        $"{id}: Hugging Face answered 408; retrying"
      );
    }

    if (status == 425 || status >= 500) {
      throw new ArtifactUpstreamException(
        $"{id}: Hugging Face answered {status}; retrying"
      );
    }

    if (response.StatusCode is HttpStatusCode.Unauthorized
                            or HttpStatusCode.NotFound) {
      /* Hugging Face answers 401 for a model that doesn't exist as well as
         for a private one. */
      throw new ArtifactMetadataException(
        $"{id}: Hugging Face has no public model with this id (HTTP {status}). " +
        "Use the id from the model's URL, e.g. openai-community/gpt2; " +
        "private models are not supported."
      );
    }

    if (!response.IsSuccessStatusCode) {
      throw new ArtifactMetadataException(
        $"{id}: Hugging Face answered {status} {response.StatusDescription}"
      );
    }

    if (response.ErrorException != null || response.Data == null) {
      logger_.LogWarning(
        "{Id}: unreadable answer from Hugging Face: {Error}",
        id,
        response.ErrorMessage
      );
      throw new ArtifactMetadataException(
        $"{id}: Hugging Face returned an answer that couldn't be read"
      );
    }

    if (string.IsNullOrEmpty(response.Data.sha)) {
      throw new ArtifactMetadataException(
        $"{id}: Hugging Face returned no commit for this model"
      );
    }

    return response.Data;
  }
}