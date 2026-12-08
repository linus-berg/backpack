// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Net;
using Core.Kernel.Exceptions;
using Processor.Galaxy.Models;
using RestSharp;

namespace Processor.Galaxy;

/// <summary>
///   Reads collections from a Galaxy server's v3 API. RestSharp doesn't throw
///   on HTTP errors, so every answer is checked here and turned into the
///   exceptions the endpoints retry: an unreachable, slow, rate limiting or
///   failing server is retried, while an answer that won't change is not.
/// </summary>
public sealed class GalaxyApi {
  /// <summary>
  ///   The environment variable that sets the API root.
  /// </summary>
  public const string C_URL_VARIABLE = "BP_GALAXY_API_URL";

  /// <summary>
  ///   The API root of the public Galaxy.
  /// </summary>
  public const string C_DEFAULT_URL = "https://galaxy.ansible.com/api/";

  private const string C_INDEX_ =
    "v3/plugin/ansible/content/published/collections/index";

  /* Galaxy returns at most 100 versions per page, whatever limit is asked
     for. */
  private const int C_PAGE_SIZE_ = 100;

  /* Stops a server whose next links never end: 1,000 pages of 100 versions
     is far more than any collection has. */
  private const int C_MAX_PAGES_ = 1000;

  private readonly RestClient client_;

  /// <summary>
  ///   Initializes a new instance of the <see cref="GalaxyApi" /> class.
  /// </summary>
  /// <param name="url">
  ///   The API root, e.g. <c>https://galaxy.ansible.com/api/</c>; null or
  ///   empty for <see cref="C_DEFAULT_URL" />.
  /// </param>
  /// <exception cref="UriFormatException"><paramref name="url" /> is not an absolute URL.</exception>
  public GalaxyApi(string? url) {
    string root = string.IsNullOrWhiteSpace(url) ? C_DEFAULT_URL : url.Trim();
    if (!root.EndsWith('/')) {
      root += "/";
    }

    this.root = new Uri(root, UriKind.Absolute);
    client_ = new RestClient(
      new RestClientOptions(this.root) {
        Timeout = TimeSpan.FromSeconds(60),
        UserAgent = "Backpack/1.0"
      }
    );
  }

  /// <summary>
  ///   The API root requests are sent to.
  /// </summary>
  public Uri root { get; }

  /// <summary>
  ///   Looks a collection up.
  /// </summary>
  /// <param name="collection">The collection.</param>
  /// <param name="token">Cancels the request.</param>
  /// <returns>The collection, or null when Galaxy has none by this name.</returns>
  public async Task<GalaxyCollection?> GetCollection(CollectionName collection,
                                                     CancellationToken token) {
    RestRequest request =
      new($"{C_INDEX_}/{collection.@namespace}/{collection.name}/");
    return await Get<GalaxyCollection>(request, collection.ToString(), token);
  }

  /// <summary>
  ///   Lists every version of a collection, page by page, newest published
  ///   first.
  /// </summary>
  /// <remarks>
  ///   Galaxy answers this list with 200 and no versions for a collection
  ///   that doesn't exist, so look the collection up first.
  /// </remarks>
  /// <param name="collection">The collection.</param>
  /// <param name="token">Cancels the requests.</param>
  /// <returns>The versions, without duplicates.</returns>
  public async Task<List<string>> GetVersions(CollectionName collection,
                                              CancellationToken token) {
    List<string> versions = new();
    HashSet<string> seen = new();
    RestRequest? request =
      new($"{C_INDEX_}/{collection.@namespace}/{collection.name}/versions/");
    request.AddQueryParameter("limit", C_PAGE_SIZE_);
    request.AddQueryParameter("offset", 0);
    for (int page = 0; request != null; page++) {
      if (page == C_MAX_PAGES_) {
        throw new ArtifactMetadataException(
          $"{collection}: Galaxy's version list goes on for more than {C_MAX_PAGES_} pages"
        );
      }

      GalaxyVersionPage result =
        await Get<GalaxyVersionPage>(request, collection.ToString(), token) ??
        throw new ArtifactMetadataException(
          $"{collection}: Galaxy has no version list for this collection"
        );
      foreach (GalaxyVersionRef version in result.data ?? []) {
        if (!string.IsNullOrEmpty(version.version) &&
            seen.Add(version.version)) {
          versions.Add(version.version);
        }
      }

      request = NextPage(collection, result.links?.next);
    }

    return versions;
  }

  /// <summary>
  ///   Reads one version: its download URL and dependencies.
  /// </summary>
  /// <param name="collection">The collection.</param>
  /// <param name="version">The version, as the version list names it.</param>
  /// <param name="token">Cancels the request.</param>
  /// <returns>The version, or null when Galaxy has no such version.</returns>
  public async Task<GalaxyVersion?> GetVersion(CollectionName collection,
                                               string version,
                                               CancellationToken token) {
    RestRequest request = new(
      $"{C_INDEX_}/{collection.@namespace}/{collection.name}/versions/" +
      $"{Uri.EscapeDataString(version)}/"
    );
    return await Get<GalaxyVersion>(
             request,
             $"{collection} {version}",
             token
           );
  }

  /// <summary>
  ///   The request for the next page, or null after the last one. The link
  ///   is an absolute path, resolved against the API root; one that points
  ///   to another server is refused rather than followed.
  /// </summary>
  private RestRequest? NextPage(CollectionName collection, string? next) {
    if (string.IsNullOrEmpty(next)) {
      return null;
    }

    if (!Uri.TryCreate(root, next, out Uri? uri) ||
        uri.Scheme != root.Scheme || uri.Authority != root.Authority) {
      throw new ArtifactMetadataException(
        $"{collection}: Galaxy's next page, {next}, is not on {root.Authority}"
      );
    }

    return new RestRequest(uri);
  }

  /// <summary>
  ///   Sends a request and checks the answer.
  /// </summary>
  /// <returns>The answer, or null for 404.</returns>
  /// <exception cref="ArtifactRateLimitedException">429, or 503 with Retry-After.</exception>
  /// <exception cref="ArtifactTimeoutException">No answer in time, or 408.</exception>
  /// <exception cref="ArtifactUpstreamException">No answer, 425 or 5xx.</exception>
  /// <exception cref="ArtifactMetadataException">Any other error, or an unreadable answer.</exception>
  private async Task<T?> Get<T>(RestRequest request, string what,
                                CancellationToken token) where T : class {
    RestResponse<T> response = await client_.ExecuteAsync<T>(request, token);
    int status = (int)response.StatusCode;
    if (status == 0) {
      /* No HTTP answer at all. */
      if (response.ResponseStatus == ResponseStatus.TimedOut) {
        throw new ArtifactTimeoutException(
          $"{what}: Galaxy did not answer in time; retrying"
        );
      }

      throw new ArtifactUpstreamException(
        $"{what}: Galaxy is unreachable ({response.ErrorMessage}); retrying",
        response.ErrorException
      );
    }

    string? retry_after = response.GetHeaderValue("Retry-After");
    if (response.StatusCode == HttpStatusCode.TooManyRequests ||
        (response.StatusCode == HttpStatusCode.ServiceUnavailable &&
         retry_after != null)) {
      throw new ArtifactRateLimitedException(
        $"{what}: Galaxy answered {status}" +
        (retry_after != null ? $" (Retry-After: {retry_after})" : "") +
        "; retrying later"
      );
    }

    if (status == 408) {
      throw new ArtifactTimeoutException(
        $"{what}: Galaxy answered 408; retrying"
      );
    }

    if (response.StatusCode == HttpStatusCode.NotFound) {
      return null;
    }

    if (status == 425 || status >= 500) {
      throw new ArtifactUpstreamException(
        $"{what}: Galaxy answered {status}; retrying"
      );
    }

    if (!response.IsSuccessStatusCode) {
      throw new ArtifactMetadataException(
        $"{what}: Galaxy answered {status} {response.StatusDescription}"
      );
    }

    if (response.ErrorException != null || response.Data == null) {
      throw new ArtifactMetadataException(
        $"{what}: Galaxy returned an answer that couldn't be read ({response.ErrorMessage})"
      );
    }

    return response.Data;
  }
}
