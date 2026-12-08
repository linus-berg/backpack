// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using Core.Kernel.Exceptions;
using Core.Kernel.Models;
using Processor.Galaxy.Models;

namespace Processor.Galaxy;

/// <summary>
///   Resolves Ansible collections from Galaxy: every version, each with its
///   tarball (collected by Collector.Http) and the collections it depends on.
/// </summary>
public class Galaxy : IGalaxy {
  private const string C_FILE_ = "collection";

  private readonly GalaxyApi api_;
  private readonly ILogger<Galaxy> logger_;

  /// <summary>
  ///   Initializes a new instance of the <see cref="Galaxy" /> class.
  /// </summary>
  /// <param name="api">The Galaxy server.</param>
  /// <param name="logger">The logger.</param>
  public Galaxy(GalaxyApi api, ILogger<Galaxy> logger) {
    api_ = api;
    logger_ = logger;
  }

  /// <inheritdoc />
  /// <exception cref="ArtifactMetadataException">
  ///   The ID is not a collection name, Galaxy has no such collection, or its
  ///   answer can't be used.
  /// </exception>
  /// <exception cref="ArtifactTransientException">
  ///   Galaxy is unreachable, slow, rate limiting or failing: retried.
  /// </exception>
  public async Task<Artifact> ProcessArtifact(Artifact artifact,
                                              CancellationToken token =
                                                default) {
    CollectionName collection = ParseId(artifact.id);
    await RequireCollection(collection, token);
    List<string> versions = await api_.GetVersions(collection, token);

    /* Every page is read on every run, although new versions come first:
       a version whose details failed on an earlier run can sit behind ones
       the artifact already has. */
    int added = 0;
    foreach (string version in versions) {
      if (artifact.HasVersion(version)) {
        continue;
      }

      if (await AddVersion(artifact, collection, version, token)) {
        added++;
      }
    }

    logger_.LogInformation(
      "{Collection}: {Versions} versions on Galaxy, {Added} new",
      collection,
      versions.Count,
      added
    );
    return artifact;
  }

  /// <inheritdoc />
  public async Task<Artifact> PreviewArtifact(Artifact artifact,
                                              CancellationToken token =
                                                default) {
    CollectionName collection = ParseId(artifact.id);
    GalaxyCollection info = await RequireCollection(collection, token);
    List<string> versions = await api_.GetVersions(collection, token);
    string? newest = info.highest_version?.version ?? versions.FirstOrDefault();
    foreach (string version in versions) {
      if (version != newest ||
          !await AddVersion(artifact, collection, version, token)) {
        artifact.AddVersion(new ArtifactVersion { version = version });
      }
    }

    return artifact;
  }

  /// <summary>
  ///   Reads a version and adds it with its tarball and dependencies.
  /// </summary>
  /// <returns>
  ///   False when Galaxy lists the version but can't say where its tarball
  ///   is; the version is left out and tried again on the next run.
  /// </returns>
  private async Task<bool> AddVersion(Artifact artifact,
                                      CollectionName collection,
                                      string version,
                                      CancellationToken token) {
    GalaxyVersion? detail = await api_.GetVersion(collection, version, token);
    if (detail == null) {
      logger_.LogWarning(
        "{Collection} {Version}: listed, but Galaxy has no details for it (404); skipped until the next run",
        collection,
        version
      );
      return false;
    }

    /* The scheme picks the collector, so only a web URL may go out. */
    if (!Uri.TryCreate(detail.download_url, UriKind.Absolute, out Uri? url) ||
        (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp)) {
      logger_.LogWarning(
        "{Collection} {Version}: Galaxy gave no usable download URL ({Url}); skipped until the next run",
        collection,
        version,
        detail.download_url
      );
      return false;
    }

    ArtifactVersion artifact_version = new() {
      version = version
    };
    artifact_version.AddFile(C_FILE_, url.AbsoluteUri);
    artifact.AddVersion(artifact_version);
    AddDependencies(artifact, collection, version, detail.metadata?.dependencies);
    return true;
  }

  /// <summary>
  ///   Adds the collections a version depends on. Their version ranges are
  ///   not used: Backpack collects every version of a dependency.
  /// </summary>
  private void AddDependencies(Artifact artifact, CollectionName collection,
                               string version,
                               Dictionary<string, string>? dependencies) {
    if (dependencies == null) {
      return;
    }

    foreach (string name in dependencies.Keys) {
      if (!CollectionName.TryParse(name, out CollectionName? dependency)) {
        logger_.LogWarning(
          "{Collection} {Version}: dependency {Dependency} is not a collection name; skipped",
          collection,
          version,
          name
        );
        continue;
      }

      if (dependency == collection) {
        continue;
      }

      artifact.AddDependency(dependency.ToString(), artifact.processor);
    }
  }

  private async Task<GalaxyCollection> RequireCollection(
    CollectionName collection, CancellationToken token) {
    GalaxyCollection info =
      await api_.GetCollection(collection, token) ??
      throw new ArtifactMetadataException(
        $"{collection}: Galaxy has no collection with this name. Use the full " +
        "name as ansible-galaxy collection install takes it, e.g. community.general."
      );
    if (info.deprecated) {
      logger_.LogInformation(
        "{Collection} is deprecated on Galaxy; collecting it anyway",
        collection
      );
    }

    return info;
  }

  private static CollectionName ParseId(string id) {
    if (!CollectionName.TryParse(id, out CollectionName? collection)) {
      throw new ArtifactMetadataException(
        $"'{id}' is not a collection name. Use namespace.name in lower case, " +
        "as ansible-galaxy collection install takes it, e.g. community.general."
      );
    }

    return collection;
  }
}
