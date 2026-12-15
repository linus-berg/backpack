// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Collections.Concurrent;
using Collector.Kernel;
using Core.Kernel;
using Core.Kernel.Exceptions;
using Core.Kernel.Git;
using Polly;
using Polly.Registry;

namespace Collector.Git;

/// <summary>
///   Handles git mirroring operations.
/// </summary>
public class Git {
  private static readonly ConcurrentDictionary<string, SemaphoreSlim> S_LOCKS_ =
    new();

  private readonly string bundle_dir_;
  private readonly string dir_;
  private readonly HostCredentials credentials_;
  private readonly FileSystem fs_;
  private readonly ResiliencePipeline<bool> git_timeout_;
  private readonly ILogger<Git> logger_;
  private readonly BundleSettings settings_;
  private readonly TimeProvider time_;
  private readonly BundleWriter writer_;

  /// <summary>
  ///   Initializes a new instance of the <see cref="Git" /> class.
  /// </summary>
  /// <param name="fs">The file system.</param>
  /// <param name="polly">The resilience pipeline provider.</param>
  /// <param name="credentials">Credentials for private git hosts.</param>
  /// <param name="settings">How bundles are made.</param>
  /// <param name="time">The clock bundle IDs and the bundle window go by.</param>
  /// <param name="logger">The logger.</param>
  public Git(FileSystem fs, ResiliencePipelineProvider<string> polly,
             HostCredentials credentials, BundleSettings settings,
             TimeProvider time, ILogger<Git> logger) {
    fs_ = fs;
    credentials_ = credentials;
    settings_ = settings;
    time_ = time;
    dir_ = fs_.GetModuleDir("git", true);
    bundle_dir_ = Path.GetFullPath(Path.Join(dir_, "/tmp", "/bundles"));
    git_timeout_ = polly.GetPipeline<bool>("git-timeout");
    logger_ = logger;
    writer_ = new BundleWriter(logger);
    ConfigureProxy();
  }

  /// <summary>
  ///   Configures the git proxy if specified in environment variables.
  /// </summary>
  private void ConfigureProxy() {
    string? proxy = Environment.GetEnvironmentVariable("HTTPS_PROXY");

    if (string.IsNullOrEmpty(proxy)) {
      return;
    }

    Bin
      .Execute(
        "git",
        args => {
          args.Add("config");
          args.Add("--global");
          args.Add("http.proxy");
          args.Add(proxy);
        },
        logger_
      )
      .Wait();
  }

  /// <summary>
  ///   Mirrors a remote repository and uploads a bundle of what changed.
  /// </summary>
  /// <param name="remote">The remote repository URL.</param>
  /// <param name="force">Upload a full bundle, whatever was uploaded before.</param>
  /// <param name="token">The cancellation token.</param>
  /// <returns>
  ///   A task that represents the asynchronous operation. The task result indicates whether the mirroring was
  ///   successful.
  /// </returns>
  public async Task<bool> Mirror(string remote, bool force,
                                 CancellationToken token) {
    Repository repository = new(remote, dir_);

    SemaphoreSlim repo_lock =
      S_LOCKS_.GetOrAdd(repository.local_path, _ => new SemaphoreSlim(1, 1));
    await repo_lock.WaitAsync(token);

    try {
      logger_.LogDebug("{Remote}: Starting", remote);
      CleanStaleResources(repository.local_path);
      CleanStaleResources(Path.Join(bundle_dir_, repository.owner));

      bool success =
        await git_timeout_.ExecuteAsync(
          async (state, lambda_token) =>
            await CloneOrUpdateLocalMirror(state, lambda_token),
          repository,
          token
        );
      logger_.LogDebug("{Remote}: {Success}", remote, success);
      if (!success) {
        LogMirrorFailure(repository);
      }

      if (success) {
        logger_.LogDebug("{Remote}: Creating bundle", remote);
        await CreateGitBundle(repository, force, token);
      }

      return success;
    } finally {
      repo_lock.Release();
    }
  }

  /// <summary>
  ///   Logs why mirroring may have failed, pointing at credentials for
  ///   private repositories. git's own error output is logged by
  ///   <see cref="Bin.Execute" />.
  /// </summary>
  /// <param name="repository">The repository that failed.</param>
  private void LogMirrorFailure(Repository repository) {
    Uri remote = new(repository.remote);
    if (credentials_.TryGet(remote, out HostCredential? _)) {
      logger_.LogError(
        "{RepositoryRemote}: Mirroring failed using the credentials configured for {Host}. Check that the token is valid, unexpired and can read this repository",
        repository.remote,
        remote.Authority
      );
    } else {
      logger_.LogError(
        "{RepositoryRemote}: Mirroring failed. If the repository is private, add credentials for {Host} to {Variable}",
        repository.remote,
        remote.Authority,
        HostCredentials.C_FILE_VARIABLE
      );
    }
  }

  /// <summary>
  ///   Cleans up stale git lock files and temporary files from the specified path.
  /// </summary>
  /// <param name="path">The path to clean.</param>
  private void CleanStaleResources(string path) {
    if (!Directory.Exists(path)) {
      return;
    }

    string[] patterns = { "*.lock", "tmp_*" };
    foreach (string pattern in patterns) {
      string[] files =
        Directory.GetFiles(path, pattern, SearchOption.AllDirectories);
      foreach (string file in files) {
        try {
          logger_.LogWarning("Removing stale resource: {File}", file);
          File.Delete(file);
        } catch (Exception ex) {
          logger_.LogError(
            ex,
            "Failed to remove stale resource: {File}",
            file
          );
        }
      }
    }
  }

  /// <summary>
  ///   Clones or updates the local mirror of a repository.
  /// </summary>
  /// <param name="repository">The repository to clone or update.</param>
  /// <param name="token">The cancellation token.</param>
  /// <returns>
  ///   A task that represents the asynchronous operation. The task result indicates whether the operation was
  ///   successful.
  /// </returns>
  private async Task<bool> CloneOrUpdateLocalMirror(
    Repository repository, CancellationToken token = default) {
    IReadOnlyDictionary<string, string?> environment =
      GitAuthentication.BuildEnvironment(
        new Uri(repository.remote),
        credentials_,
        out bool has_credentials
      );
    if (has_credentials) {
      logger_.LogDebug(
        "{RepositoryRemote}: Using credentials for {Host}",
        repository.remote,
        new Uri(repository.remote).Authority
      );
    }

    if (!Directory.Exists(repository.local_path)) {
      Directory.CreateDirectory(Path.Join(dir_, repository.owner));
      // Clone the mirror repository
      logger_.LogInformation(
        "{RepositoryRemote}: Cloning initial repository",
        repository.remote
      );

      return await Bin.Execute(
               "git",
               args => {
                 args.Add("clone");
                 args.Add("--mirror");
                 args.Add(repository.remote);
                 args.Add(repository.local_path);
               },
               logger_,
               token: token,
               environment: environment
             );
    }

    // Fetch updates to the mirror repository
    logger_.LogDebug("{RepositoryRemote}: Fetching updates", repository.remote);
    return await Bin.Execute(
             "git",
             args => {
               args.Add("remote");
               args.Add("update");
               args.Add("--prune");
             },
             logger_,
             repository.local_path,
             token: token,
             environment: environment
           );
  }

  /// <summary>
  ///   Uploads a bundle of what changed in a mirror, with a delta link. It
  ///   is made against the state uploaded at least the bundle window ago
  ///   (see <see cref="ShippedBundles.SelectBasis" />), so that it also
  ///   carries what lost bundles of that time carried, and in full the first
  ///   time or when forced. Nothing is uploaded when no bundle of the window
  ///   could be missing anything. The upload is recorded only once it and
  ///   its delta link are stored: a bundle that didn't make it is covered by
  ///   the next one.
  /// </summary>
  /// <param name="repository">The repository to bundle.</param>
  /// <param name="force">Make a full bundle.</param>
  /// <param name="token">The cancellation token.</param>
  /// <returns>A task that represents the asynchronous operation.</returns>
  /// <exception cref="ArtifactStorageException">The upload failed.</exception>
  private async Task CreateGitBundle(Repository repository, bool force,
                                     CancellationToken token) {
    string bundle_dir = Path.Join(bundle_dir_, repository.owner);
    Directory.CreateDirectory(bundle_dir);
    DeleteLeftoverBundles(bundle_dir, repository.name);

    ShippedBundles shipped = ShippedBundles.Load(repository.local_path, logger_);
    (string? head, Dictionary<string, string> refs) =
      await writer_.ReadState(repository.local_path, token);
    DateTime now = time_.GetUtcNow().UtcDateTime;
    GitBundleManifest? window_basis = shipped.SelectBasis(now, settings_.window);
    GitBundleManifest? basis = force ? null : window_basis;
    if (basis != null && shipped.AllHaveState(basis, head, refs)) {
      logger_.LogInformation(
        "{RepositoryRemote}: Unchanged since {Basis}, nothing to upload",
        repository.remote,
        basis.id
      );
      return;
    }

    GitBundleManifest manifest = new(
      GitBundleName.NextId(now, shipped.newest?.id),
      basis?.id,
      head,
      refs
    );
    string bundle_file_path = Path.Combine(
      bundle_dir,
      GitBundleName.Format(repository.name, manifest.id)
    );

    try {
      if (!await writer_.Write(repository.local_path, bundle_file_path, manifest, basis, token)) {
        return;
      }

      logger_.LogInformation(
        "{RepositoryRemote}: Bundled {Kind} ({Size} bytes), pushing {BundleFilePath} to S3",
        repository.remote,
        basis == null ? "in full" : $"the changes since {basis.id}",
        new FileInfo(bundle_file_path).Length,
        bundle_file_path
      );
      string storage_path = await PushToStorage(bundle_file_path);
      bool linked = await fs_.CreateDeltaLink(
                      "git",
                      $"git://{Path.GetRelativePath(bundle_dir_, bundle_file_path)}",
                      storage_path
                    );
      if (!linked) {
        logger_.LogError(
          "{RepositoryRemote}: Could not write the delta link of {StoragePath}; the next bundle carries its changes again",
          repository.remote,
          storage_path
        );
        return;
      }

      shipped.Record(manifest, window_basis);
    } finally {
      DeleteBundle(bundle_file_path);
    }
  }

  /// <summary>
  ///   Deletes the bundles of a repository that a run before didn't get to
  ///   delete, e.g. because the process stopped.
  /// </summary>
  private void DeleteLeftoverBundles(string bundle_dir, string repository) {
    foreach (string file in Directory.GetFiles(bundle_dir)) {
      GitBundleName.Parse(Path.GetFileName(file), out string name, out string? id);
      if (id != null && name == repository) {
        DeleteBundle(file);
      }
    }
  }

  private void DeleteBundle(string bundle_file_path) {
    if (!File.Exists(bundle_file_path)) {
      return;
    }

    try {
      File.Delete(bundle_file_path);
    } catch (Exception ex) {
      logger_.LogError(ex, "Could not delete {BundleFilePath}", bundle_file_path);
    }
  }

  /// <summary>
  ///   Pushes the git bundle to storage.
  /// </summary>
  /// <param name="bundle_file_path">The path to the bundle file.</param>
  /// <returns>The key it was stored at.</returns>
  /// <exception cref="ArtifactStorageException">The upload failed.</exception>
  private async Task<string> PushToStorage(string bundle_file_path) {
    if (!File.Exists(bundle_file_path)) {
      throw new FileNotFoundException($"{bundle_file_path} not found on disk.");
    }

    /* Open bundle and stream to S3 */
    logger_.LogDebug("Opening: {BundleFilePath}", bundle_file_path);
    string storage_path =
      Path.Join("git", Path.GetRelativePath(bundle_dir_, bundle_file_path));
    bool success;
    await using (Stream stream = File.OpenRead(bundle_file_path)) {
      success = await fs_.PutFile(storage_path, stream);
    }

    if (!success) {
      throw new ArtifactStorageException($"Failed to upload {bundle_file_path}");
    }

    return storage_path;
  }
}