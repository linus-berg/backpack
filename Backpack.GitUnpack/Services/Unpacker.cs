using System.Collections.Concurrent;
using Backpack.GitUnpack.Models;
using Core.Kernel.Git;

namespace Backpack.GitUnpack.Services;

public class Unpacker {
  /* A bundle is moved to the error directory once this many passes in a row
     have failed to apply the same, unchanged file. A file that changes in
     between (a copy still in progress, or a newer bundle) starts again. */
  private const int C_MAX_ATTEMPTS_ = 3;

  private readonly BundleApplier applier_;
  private readonly string archive_dir_;
  private readonly string? error_dir_;
  private readonly ConcurrentDictionary<string, Failure> failures_ = new();
  private readonly string in_dir_;
  private readonly ILogger<Unpacker> logger_;
  private readonly string repo_dir_;
  private readonly ConcurrentDictionary<string, Waiting> waiting_ = new();
  private readonly ConcurrentDictionary<string, byte> warned_ = new();

  public Unpacker(BundleApplier applier, ILogger<Unpacker> logger) {
    applier_ = applier;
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
    List<GitBundle> bundles = new();
    foreach (string file in Directory.GetFiles(in_dir_, "*", SearchOption.AllDirectories)) {
      if (Path.GetFileName(file).StartsWith("__IGNORE__")) {
        continue;
      }

      string? owner = Path.GetDirectoryName(Path.GetRelativePath(in_dir_, file));
      if (string.IsNullOrEmpty(owner)) {
        if (warned_.TryAdd(file, 0)) {
          logger_.LogWarning(
            "Ignoring {File}: bundles go in <host>/<owner path>/ below {Input}",
            file,
            in_dir_
          );
        }

        continue;
      }

      bundles.Add(new GitBundle(file, owner, repo_dir_));
    }

    /* Forget what was noted about files that are gone: applied, moved away
       or deleted. */
    HashSet<string> present = bundles.Select(b => b.filepath).ToHashSet();
    foreach (string path in failures_.Keys.Concat(waiting_.Keys).Concat(warned_.Keys)) {
      if (!present.Contains(path) && !File.Exists(path)) {
        failures_.TryRemove(path, out _);
        waiting_.TryRemove(path, out _);
        warned_.TryRemove(path, out _);
      }
    }

    /* The bundles of one repository one after the other, oldest first;
       repositories in parallel. A bundle from before incremental bundles
       has no ID and counts as the oldest. */
    IEnumerable<List<GitBundle>> repositories =
      bundles.GroupBy(b => b.repository_dir)
             .Select(
               g => g.OrderBy(b => b.id ?? "", StringComparer.Ordinal).ToList()
             );
    await Parallel.ForEachAsync(
      repositories,
      token,
      async (repository, cancellation_token) => {
        try {
          await ProcessRepository(repository, cancellation_token);
        } catch (OperationCanceledException) when (cancellation_token.IsCancellationRequested) {
        } catch (Exception e) {
          logger_.LogError(e, "Failed to apply the bundles of {Repository}", repository[0].repository_dir);
        }
      }
    );

    return 0;
  }

  /// <summary>
  ///   Applies the bundles of one repository. Every bundle brings the whole
  ///   state, and usually also what the bundles before it brought, so the
  ///   newest is tried first: if it applies, the others are superseded. If
  ///   it needs an earlier one, they are applied oldest first, as far as
  ///   they go.
  /// </summary>
  /// <param name="bundles">The repository's bundles, oldest first.</param>
  /// <param name="token">Cancels git.</param>
  private async Task ProcessRepository(List<GitBundle> bundles,
                                       CancellationToken token) {
    GitBundle newest = bundles[^1];
    ApplyResult? result = await ProcessBundle(newest, token);
    if (result is ApplyResult.APPLIED or ApplyResult.SUPERSEDED) {
      foreach (GitBundle older in bundles.SkipLast(1)) {
        Discard(older, $"superseded by {Path.GetFileName(newest.filepath)}");
      }

      return;
    }

    if (bundles.Count == 1) {
      return;
    }

    bool progressed = false;
    foreach (GitBundle bundle in bundles.SkipLast(1)) {
      ApplyResult? older = await ProcessBundle(bundle, token);
      if (older is not (ApplyResult.APPLIED or ApplyResult.SUPERSEDED)) {
        return;
      }

      progressed = true;
    }

    /* A damaged file stays damaged; only a bundle that was waiting can
       apply now. */
    if (progressed && result == ApplyResult.WAITING) {
      await ProcessBundle(newest, token);
    }
  }

  /// <returns>What became of the bundle, or null if its file is gone or the pass was stopped.</returns>
  private async Task<ApplyResult?> ProcessBundle(GitBundle bundle,
                                                 CancellationToken token) {
    /* Taken before git reads the file, so that a file still being written
       counts as changed on the next pass. */
    if (BundleState.Of(bundle.filepath) is not { } state) {
      return null;
    }

    logger_.LogDebug("Processing: {BundleFilepath}", bundle.filepath);
    ApplyOutcome outcome;
    try {
      outcome = await applier_.Apply(bundle, token);
    } catch (OperationCanceledException) when (token.IsCancellationRequested) {
      /* git was stopped by the shutdown; the bundle may be fine. */
      return null;
    } catch (Exception e) {
      logger_.LogError(e, "Failed to apply {Bundle}", bundle.filepath);
      outcome = new ApplyOutcome(ApplyResult.FAILED, e.Message);
    }

    switch (outcome.result) {
      case ApplyResult.APPLIED:
        failures_.TryRemove(bundle.filepath, out _);
        waiting_.TryRemove(bundle.filepath, out _);
        Archive(bundle);
        logger_.LogInformation(
          "Applied {Bundle} to {Mirror}: {Changes}",
          bundle.filepath,
          bundle.repository_dir,
          outcome.message
        );
        break;
      case ApplyResult.SUPERSEDED:
        Discard(bundle, outcome.message);
        break;
      case ApplyResult.WAITING:
        failures_.TryRemove(bundle.filepath, out _);
        Waiting waiting = new(state, outcome.message);
        /* Logged once, not on every pass. */
        if (!waiting_.TryGetValue(bundle.filepath, out Waiting? logged) || logged != waiting) {
          waiting_[bundle.filepath] = waiting;
          logger_.LogWarning(
            "Not applying {Bundle} yet: {Reason}. It stays in the input directory until it can be applied, or a newer bundle supersedes it",
            bundle.filepath,
            outcome.message
          );
        }

        break;
      case ApplyResult.FAILED:
        waiting_.TryRemove(bundle.filepath, out _);
        HandleFailure(bundle, state, outcome.message);
        break;
    }

    return outcome.result;
  }

  private void HandleFailure(GitBundle bundle, BundleState state,
                             string reason) {
    if (error_dir_ == null) {
      logger_.LogError(
        "Failed to apply {Bundle}: {Reason}; trying again on the next pass",
        bundle.filepath,
        reason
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
        "Failed to apply {Bundle} (attempt {Attempt} of {MaxAttempts}): {Reason}; trying again on the next pass",
        bundle.filepath,
        failure.attempts,
        C_MAX_ATTEMPTS_,
        reason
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
      "Failed to apply {Bundle} {MaxAttempts} times: {Reason}; moved it to {Destination}. Move it back to try again",
      bundle.filepath,
      C_MAX_ATTEMPTS_,
      reason,
      destination
    );
  }

  /// <summary>
  ///   Moves an applied bundle to the archive, which keeps the last applied
  ///   bundle of each repository.
  /// </summary>
  private void Archive(GitBundle bundle) {
    string destination = MoveInto(archive_dir_, bundle);
    foreach (string file in Directory.GetFiles(Path.GetDirectoryName(destination)!)) {
      GitBundleName.Parse(Path.GetFileName(file), out string repository, out _);
      if (repository == bundle.repository && file != destination) {
        TryDelete(file);
      }
    }
  }

  /// <summary>
  ///   Deletes a bundle the mirror doesn't need: it already has that state
  ///   or a newer one.
  /// </summary>
  private void Discard(GitBundle bundle, string reason) {
    if (!File.Exists(bundle.filepath)) {
      return;
    }

    failures_.TryRemove(bundle.filepath, out _);
    waiting_.TryRemove(bundle.filepath, out _);
    if (TryDelete(bundle.filepath)) {
      logger_.LogInformation("Deleted {Bundle}: {Reason}", bundle.filepath, reason);
    }
  }

  private bool TryDelete(string file) {
    try {
      File.Delete(file);
      return true;
    } catch (Exception e) {
      logger_.LogWarning(e, "Could not delete {File}", file);
      return false;
    }
  }

  /// <summary>
  ///   Moves a bundle to <c>&lt;root&gt;/&lt;owner&gt;/&lt;file name&gt;</c>,
  ///   replacing a file of that name.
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

  /// <summary>
  ///   Why a bundle, in this state, can't be applied yet.
  /// </summary>
  private sealed record Waiting(BundleState state, string reason);
}
