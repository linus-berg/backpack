using System.Collections.Concurrent;
using Backpack.GitUnpack.Models;
using Core.Kernel;

namespace Backpack.GitUnpack.Services;

public class Unpacker {
  /* A bundle is moved to the error directory once this many passes in a row
     have failed to apply the same, unchanged file. A file that changes in
     between (a copy still in progress, or a newer bundle) starts again. */
  private const int C_MAX_ATTEMPTS_ = 3;

  private readonly string archive_dir_;
  private readonly string? error_dir_;
  private readonly ConcurrentDictionary<string, Failure> failures_ = new();
  private readonly string in_dir_;
  private readonly ILogger<Unpacker> logger_;
  private readonly string repo_dir_;

  /* TODO: This class should probably be cleaned up */
  public Unpacker(ILogger<Unpacker> logger) {
    logger_ = logger;
    in_dir_ = Environment.GetEnvironmentVariable("GIT_BUNDLE_INPUT") ??
              throw new InvalidOperationException("GIT_BUNDLE_INPUT not set.");
    archive_dir_ = Environment.GetEnvironmentVariable("GIT_BUNDLE_ARCHIVE") ??
                   throw new InvalidOperationException(
                     "GIT_BUNDLE_ARCHIVE not set."
                   );
    repo_dir_ = Environment.GetEnvironmentVariable("GIT_BUNDLE_REPOS") ??
                throw new InvalidOperationException(
                  "GIT_BUNDLE_REPOS not set."
                );
    string? error_dir = Environment.GetEnvironmentVariable("GIT_BUNDLE_ERROR");
    if (string.IsNullOrWhiteSpace(error_dir)) {
      logger_.LogInformation(
        "GIT_BUNDLE_ERROR not set: bundles that can't be applied stay in {Input} and are tried again on every pass",
        in_dir_
      );
    } else {
      error_dir_ = error_dir;
    }
  }

  public async Task<int> ProcessBundles(CancellationToken token) {
    List<GitBundle> bundles =
      Directory.GetFiles(in_dir_, "*", SearchOption.AllDirectories)
               .Select(
                 f => {
                   string relative_path = Path.GetRelativePath(in_dir_, f);
                   string? directory = Path.GetDirectoryName(relative_path);
                   if (string.IsNullOrEmpty(directory)) {
                     throw new ArgumentException(
                       $"Could not get directory of ${relative_path}"
                     );
                   }

                   return new GitBundle(f, directory);
                 }
               )
               .ToList();

    /* Forget the failures of bundles that are gone: applied, moved away or
       deleted. */
    HashSet<string> present = bundles.Select(b => b.filepath).ToHashSet();
    foreach (string path in failures_.Keys) {
      if (!present.Contains(path)) {
        failures_.TryRemove(path, out _);
      }
    }

    await Parallel.ForEachAsync(
      bundles,
      token,
      async (git_bundle, cancellation_token) => {
        /* Order by To date */
        if (Path.GetFileName(git_bundle.filepath).StartsWith("__IGNORE__")) {
          return;
        }

        try {
          await ProcessBundle(git_bundle, cancellation_token);
        } catch (Exception e) {
          logger_.LogError(e, "Failed to apply {Arg1Filepath}", git_bundle.filepath);
        }
      }
    );

    return 0;
  }

  private async Task ProcessBundle(GitBundle bundle, CancellationToken token) {
    /* Taken before git reads the file, so that a file still being written
       counts as changed on the next pass. */
    if (BundleState.Of(bundle.filepath) is not { } state) {
      return;
    }

    if (await TryApplyBundle(bundle, token)) {
      failures_.TryRemove(bundle.filepath, out _);
      return;
    }

    /* git was stopped by the shutdown; the bundle may be fine. */
    if (token.IsCancellationRequested) {
      return;
    }

    HandleFailure(bundle, state);
  }

  private void HandleFailure(GitBundle bundle, BundleState state) {
    if (error_dir_ == null) {
      logger_.LogError(
        "Failed to apply {Bundle}; trying again on the next pass",
        bundle.filepath
      );
      return;
    }

    Failure failure = failures_.AddOrUpdate(
      bundle.filepath,
      _ => new Failure(state, 1),
      (_, previous) => previous.state == state
                         ? previous with { attempts = previous.attempts + 1 }
                         : new Failure(state, 1)
    );
    if (failure.attempts < C_MAX_ATTEMPTS_) {
      logger_.LogWarning(
        "Failed to apply {Bundle} (attempt {Attempt} of {MaxAttempts}); trying again on the next pass",
        bundle.filepath,
        failure.attempts,
        C_MAX_ATTEMPTS_
      );
      return;
    }

    /* Replaced or still being written since the attempt: the next pass
       tries what is there now. */
    if (BundleState.Of(bundle.filepath) != state) {
      return;
    }

    string destination = MoveInto(error_dir_, bundle);
    failures_.TryRemove(bundle.filepath, out _);
    logger_.LogError(
      "Failed to apply {Bundle} {MaxAttempts} times; moved it to {Destination}. Move it back to try again",
      bundle.filepath,
      C_MAX_ATTEMPTS_,
      destination
    );
  }

  private async Task<bool> TryApplyBundle(GitBundle bundle,
                                          CancellationToken token = default) {
    logger_.LogInformation("Processing: {BundleFilepath}", bundle.filepath);
    bool is_valid = await CheckIfValid(bundle, token);
    if (!is_valid) {
      return false;
    }

    bool success = false;
    if (!Directory.Exists(bundle.repository_dir)) {
      string dir = Path.Join(repo_dir_, bundle.owner);
      Directory.CreateDirectory(dir);
      success = await Bin.Execute(
                  "git",
                  args => {
                    args.Add("clone");
                    args.Add("--mirror");
                    args.Add(bundle.filepath);
                    args.Add(bundle.repository);
                  },
                  logger_,
                  dir,
                  token: token
                );
    } else {
      /* --prune, as Collector.Git does on its side. Without it, refs deleted
         upstream stay in the mirror, and a ref created where a deleted one
         was (branch release replaced by release/1.0) can't be written, which
         fails the whole update. */
      success = await Bin.Execute(
                  "git",
                  args => {
                    args.Add("remote");
                    args.Add("update");
                    args.Add("--prune");
                  },
                  logger_,
                  bundle.repository_dir,
                  0,
                  token
                );
    }

    if (success) {
      await Cleanup(bundle);
    }

    return success;
  }

  private async Task<bool> CheckIfValid(GitBundle bundle,
                                        CancellationToken token = default) {
    /* If initial dir does not exist, it must be valid. */
    if (!Directory.Exists(bundle.repository_dir)) {
      return true;
    }

    /* If incremental bundle validate bundle */
    bool is_valid =
      await Bin.Execute(
        "git",
        args => {
          args.Add("bundle");
          args.Add("verify");
          args.Add(bundle.filepath);
        },
        logger_,
        bundle.repository_dir,
        0,
        token
      );
    return is_valid;
  }

  private async Task Cleanup(GitBundle bundle) {
    if (!Directory.Exists(bundle.repository_dir)) {
      return;
    }

    await UpdateServerInfo(bundle);
    MoveInto(archive_dir_, bundle);
  }

  private async Task UpdateServerInfo(GitBundle bundle,
                                      CancellationToken token = default) {
    await Bin.Execute(
      "git",
      args => { args.Add("update-server-info"); },
      logger_,
      bundle.repository_dir,
      0,
      token
    );
  }

  /// <summary>
  ///   Moves a bundle to <c>&lt;root&gt;/&lt;owner&gt;/&lt;file name&gt;</c>,
  ///   replacing an earlier one.
  /// </summary>
  /// <returns>The bundle's new path.</returns>
  private static string MoveInto(string root, GitBundle bundle) {
    string dir = Path.Join(root, bundle.owner);
    Directory.CreateDirectory(dir);
    string destination = Path.Join(dir, Path.GetFileName(bundle.filepath));
    File.Move(bundle.filepath, destination, true);
    return destination;
  }

  /// <summary>
  ///   What a bundle file looked like when an attempt to apply it began.
  /// </summary>
  private readonly record struct BundleState(long length,
                                             DateTime last_write_utc) {
    /// <returns>The file's state, or null if it doesn't exist.</returns>
    public static BundleState? Of(string path) {
      FileInfo file = new(path);
      return file.Exists
               ? new BundleState(file.Length, file.LastWriteTimeUtc)
               : null;
    }
  }

  /// <summary>
  ///   Failed attempts in a row on a bundle in the same state.
  /// </summary>
  private sealed record Failure(BundleState state, int attempts);
}
