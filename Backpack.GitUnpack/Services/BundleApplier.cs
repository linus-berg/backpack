using System.Text;
using Backpack.GitUnpack.Models;
using CliWrap.Builders;
using Core.Kernel;
using Core.Kernel.Git;

namespace Backpack.GitUnpack.Services;

/// <summary>
///   What became of a bundle.
/// </summary>
public enum ApplyResult {
  /// <summary>The mirror is now in the bundle's state.</summary>
  APPLIED,

  /// <summary>The mirror already has this bundle's or a newer state.</summary>
  SUPERSEDED,

  /// <summary>
  ///   The mirror lacks what an earlier bundle brings: one still to come, or
  ///   lost. Nothing was changed.
  /// </summary>
  WAITING,

  /// <summary>The bundle can't be applied, e.g. because the file is damaged.</summary>
  FAILED
}

/// <summary>
///   The outcome of applying a bundle.
/// </summary>
/// <param name="result">What became of it.</param>
/// <param name="message">Why, or what changed.</param>
public sealed record ApplyOutcome(ApplyResult result, string message);

/// <summary>
///   Brings a bare mirror to the state of a Collector.Git bundle. The bundle
///   carries only the objects the mirror doesn't have yet, so its own ref
///   list isn't the whole state; the manifest inside it is (see
///   <see cref="GitBundleManifest" />). A bundle from before incremental
///   bundles carries every ref, so its ref list is the state.
/// </summary>
public sealed class BundleApplier {
  /* Where the ID of the last applied bundle is kept, in the mirror's config. */
  private const string C_APPLIED_KEY_ = "backpack.applied";

  private readonly ILogger<BundleApplier> logger_;

  public BundleApplier(ILogger<BundleApplier> logger) {
    logger_ = logger;
  }

  /// <summary>
  ///   Applies a bundle. Nothing in the mirror changes unless every object
  ///   the new state needs is there, so a bundle that comes too early can be
  ///   applied once the bundles before it arrive.
  /// </summary>
  /// <param name="bundle">The bundle.</param>
  /// <param name="token">Cancels git.</param>
  /// <returns>What became of it.</returns>
  public async Task<ApplyOutcome> Apply(GitBundle bundle,
                                        CancellationToken token) {
    BundleHeader? header = BundleHeader.Read(bundle.filepath);
    if (header == null) {
      return new ApplyOutcome(
        ApplyResult.FAILED,
        "not a git bundle, or it ends inside its header"
      );
    }

    string dir = bundle.repository_dir;
    bool created = false;
    if (Directory.Exists(dir)) {
      string? applied = await GetApplied(dir, token);
      if (applied != null && (bundle.id == null ||
                              string.CompareOrdinal(bundle.id, applied) <= 0)) {
        return new ApplyOutcome(
          ApplyResult.SUPERSEDED,
          $"the mirror already has the state of {applied}"
        );
      }
    } else if (header.prerequisites.Count > 0) {
      return new ApplyOutcome(
        ApplyResult.WAITING,
        "there is no mirror yet, and this bundle only has the changes since an earlier one: it needs a full bundle first (Force collect in Backpack)"
      );
    } else {
      Directory.CreateDirectory(Path.GetDirectoryName(dir)!);
      BinResult init = await Git(
                         Path.GetDirectoryName(dir)!,
                         args => args.Add("init").Add("--bare").Add("-q").Add(dir),
                         token: token
                       );
      if (!init.success) {
        return new ApplyOutcome(ApplyResult.FAILED, $"git init failed: {init.std_err.Trim()}");
      }

      created = true;
    }

    ApplyOutcome outcome;
    try {
      outcome = await Apply(bundle, header, token);
    } catch {
      DeleteIfCreated(created, dir);
      throw;
    }

    if (outcome.result != ApplyResult.APPLIED) {
      DeleteIfCreated(created, dir);
    }

    return outcome;
  }

  private async Task<ApplyOutcome> Apply(GitBundle bundle, BundleHeader header,
                                         CancellationToken token) {
    string dir = bundle.repository_dir;
    int missing = await CountMissing(dir, header.prerequisites, token);
    if (missing > 0) {
      return new ApplyOutcome(
        ApplyResult.WAITING,
        $"the mirror lacks {missing} commit(s) this bundle builds on; an earlier bundle brings them"
      );
    }

    BinResult verified = await Git(
                           dir,
                           /* Not -q: that also drops the reason it fails. */
                           args => args.Add("bundle").Add("verify").Add(bundle.filepath),
                           token: token
                         );
    if (!verified.success) {
      /* The commits are there, but not their whole history: an earlier
         bundle brings it. */
      return verified.std_err.Contains("prerequisite")
               ? new ApplyOutcome(ApplyResult.WAITING, $"the history of the commits this bundle builds on is incomplete; an earlier bundle brings it ({FirstLine(verified.std_err)})")
               : new ApplyOutcome(ApplyResult.FAILED, $"git bundle verify failed: {verified.std_err.Trim()}");
    }

    BinResult unbundled = await Git(
                            dir,
                            args => args.Add("bundle").Add("unbundle").Add(bundle.filepath),
                            token: token
                          );
    if (!unbundled.success) {
      return new ApplyOutcome(ApplyResult.FAILED, $"git bundle unbundle failed: {unbundled.std_err.Trim()}");
    }

    GitBundleManifest manifest;
    try {
      manifest = await ReadManifest(dir, bundle, header, token);
    } catch (FormatException e) {
      return new ApplyOutcome(ApplyResult.FAILED, e.Message);
    }

    if (bundle.id != null && manifest.id != bundle.id) {
      return new ApplyOutcome(
        ApplyResult.FAILED,
        $"the file is named after {bundle.id}, but holds bundle {manifest.id}"
      );
    }

    /* git bundle verify only checks the commits the new ones build on. A ref
       that didn't change since a lost bundle can point at a commit only that
       bundle brought, so check everything the new refs reach, as git fetch
       does; it stops at what the current refs already reach. */
    BinResult connected = await Git(
                            dir,
                            args => args.Add("rev-list")
                                        .Add("--objects")
                                        .Add("--stdin")
                                        .Add("--not")
                                        .Add("--all")
                                        .Add("--quiet"),
                            string.Join('\n', manifest.refs.Values.Distinct()) + "\n",
                            token
                          );
    if (!connected.success) {
      return new ApplyOutcome(
        ApplyResult.WAITING,
        $"objects the new refs need are missing, an earlier bundle brings them ({FirstLine(connected.std_err)})"
      );
    }

    return await UpdateRefs(dir, manifest, bundle.id != null, token);
  }

  /// <summary>
  ///   Gives the mirror exactly the manifest's refs and HEAD.
  /// </summary>
  private async Task<ApplyOutcome> UpdateRefs(string dir,
                                              GitBundleManifest manifest,
                                              bool record, CancellationToken token) {
    BinResult listed = await Git(
                         dir,
                         args => args.Add("for-each-ref")
                                     .Add("--format=%(objectname) %(refname)"),
                         token: token
                       );
    if (!listed.success) {
      return new ApplyOutcome(ApplyResult.FAILED, $"git for-each-ref failed: {listed.std_err.Trim()}");
    }

    Dictionary<string, string> current = new(StringComparer.Ordinal);
    foreach (string line in listed.std_out.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
      string[] entry = line.Split(' ', 2);
      if (entry.Length == 2) {
        current[entry[1]] = entry[0];
      }
    }

    List<string> deletions = current.Keys
                                    .Where(name => !manifest.refs.ContainsKey(name))
                                    .ToList();
    List<string> updates = manifest.refs
                                   .Where(r => !current.TryGetValue(r.Key, out string? id) || id != r.Value)
                                   .Select(r => r.Key)
                                   .ToList();

    /* Deletions in a transaction of their own: git can't delete
       refs/heads/release and create refs/heads/release/1.0 in one. A failure
       in between leaves refs deleted, which applying the bundle again
       finishes, since the manifest is the whole state. */
    string? error =
      await Transaction(dir, deletions.Select(name => $"delete {name}"), token) ??
      await Transaction(dir, updates.Select(name => $"update {name} {manifest.refs[name]}"), token);
    if (error != null) {
      return new ApplyOutcome(ApplyResult.FAILED, $"git update-ref failed: {error}");
    }

    if (manifest.head != null) {
      BinResult head = await Git(dir, args => args.Add("symbolic-ref").Add("-q").Add("HEAD"), token: token);
      if (!head.success || head.std_out.Trim() != manifest.head) {
        BinResult set = await Git(dir, args => args.Add("symbolic-ref").Add("HEAD").Add(manifest.head), token: token);
        if (!set.success) {
          return new ApplyOutcome(ApplyResult.FAILED, $"git symbolic-ref failed: {set.std_err.Trim()}");
        }
      }
    }

    if (record) {
      BinResult recorded = await Git(dir, args => args.Add("config").Add(C_APPLIED_KEY_).Add(manifest.id), token: token);
      if (!recorded.success) {
        return new ApplyOutcome(ApplyResult.FAILED, $"git config failed: {recorded.std_err.Trim()}");
      }
    }

    await Housekeeping(dir, token);
    return new ApplyOutcome(
      ApplyResult.APPLIED,
      $"{updates.Count} ref(s) created or moved, {deletions.Count} deleted"
    );
  }

  /// <summary>
  ///   Runs one ref transaction with <c>git update-ref --stdin</c>.
  /// </summary>
  /// <returns>Null on success, otherwise git's error.</returns>
  private static async Task<string?> Transaction(string dir,
                                                 IEnumerable<string> commands,
                                                 CancellationToken token) {
    StringBuilder input = new();
    foreach (string command in commands) {
      input.Append(command).Append('\n');
    }

    if (input.Length == 0) {
      return null;
    }

    input.Insert(0, "start\n").Append("prepare\ncommit\n");
    /* --no-deref: a symbolic ref is replaced or deleted itself, never the
       ref it points at. */
    BinResult result = await Git(
                         dir,
                         args => args.Add("update-ref").Add("--no-deref").Add("--stdin"),
                         input.ToString(),
                         token
                       );
    return result.success ? null : result.std_err.Trim();
  }

  /// <summary>
  ///   Keeps the mirror servable over dumb HTTP, and repacks it once the
  ///   bundles' packs add up (<c>gc.autoPackLimit</c>).
  /// </summary>
  private async Task Housekeeping(string dir, CancellationToken token) {
    BinResult info = await Git(dir, args => args.Add("update-server-info"), token: token);
    if (!info.success) {
      logger_.LogWarning("{Mirror}: git update-server-info failed: {Error}", dir, info.std_err.Trim());
    }

    /* In the foreground, so that it doesn't run while the next bundle is
       applied. */
    BinResult gc = await Git(
                     dir,
                     args => args.Add("-c").Add("gc.autoDetach=false")
                                 .Add("gc").Add("--auto").Add("--quiet"),
                     token: token
                   );
    if (!gc.success) {
      logger_.LogWarning("{Mirror}: git gc --auto failed: {Error}", dir, gc.std_err.Trim());
    }
  }

  /// <summary>
  ///   The manifest in the bundle, or for a bundle from before incremental
  ///   bundles, its ref list, which is then the whole state.
  /// </summary>
  /// <exception cref="FormatException">The manifest can't be read.</exception>
  private async Task<GitBundleManifest> ReadManifest(string dir, GitBundle bundle,
                                                     BundleHeader header,
                                                     CancellationToken token) {
    string? blob = header.refs
                         .Where(r => r.name == GitBundleManifest.C_REF)
                         .Select(r => r.id)
                         .FirstOrDefault();
    if (blob != null) {
      BinResult text = await Git(dir, args => args.Add("cat-file").Add("blob").Add(blob), token: token);
      if (!text.success) {
        throw new FormatException($"Can't read the bundle's manifest: {text.std_err.Trim()}");
      }

      return GitBundleManifest.Parse(text.std_out);
    }

    if (bundle.id != null) {
      throw new FormatException("The bundle has no manifest");
    }

    Dictionary<string, string> refs = new(StringComparer.Ordinal);
    string? head_id = null;
    foreach ((string id, string name) in header.refs) {
      if (name == "HEAD") {
        head_id = id;
      } else {
        refs[name] = id;
      }
    }

    return new GitBundleManifest("", null, GuessHead(head_id, refs), refs);
  }

  /// <summary>
  ///   The branch an old bundle's HEAD was, as <c>git clone</c> guesses it:
  ///   main or master if one is at HEAD's commit, otherwise the first branch
  ///   that is.
  /// </summary>
  private static string? GuessHead(string? head_id,
                                   IReadOnlyDictionary<string, string> refs) {
    if (head_id == null) {
      return null;
    }

    string[] preferred = { "refs/heads/main", "refs/heads/master" };
    return preferred.FirstOrDefault(
             name => refs.TryGetValue(name, out string? id) && id == head_id
           ) ??
           refs.Where(r => r.Key.StartsWith("refs/heads/") && r.Value == head_id)
               .Select(r => r.Key)
               .Order(StringComparer.Ordinal)
               .FirstOrDefault();
  }

  private static async Task<int> CountMissing(string dir,
                                              IReadOnlyList<string> objects,
                                              CancellationToken token) {
    if (objects.Count == 0) {
      return 0;
    }

    BinResult checked_objects = await Git(
                                  dir,
                                  args => args.Add("cat-file").Add("--batch-check"),
                                  string.Join('\n', objects) + "\n",
                                  token
                                );
    if (!checked_objects.success) {
      return objects.Count;
    }

    return checked_objects.std_out
                          .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                          .Count(line => line.EndsWith(" missing"));
  }

  private static async Task<string?> GetApplied(string dir,
                                                CancellationToken token) {
    BinResult applied = await Git(dir, args => args.Add("config").Add("--get").Add(C_APPLIED_KEY_), token: token);
    string value = applied.std_out.Trim();
    return applied.success && GitBundleName.IsId(value) ? value : null;
  }

  private void DeleteIfCreated(bool created, string dir) {
    if (!created) {
      return;
    }

    try {
      Directory.Delete(dir, true);
    } catch (Exception e) {
      logger_.LogWarning(e, "Could not delete {Mirror}", dir);
    }
  }

  private static string FirstLine(string text) {
    return text.Trim().Split('\n')[0];
  }

  private static Task<BinResult> Git(string dir, Action<ArgumentsBuilder> args,
                                     string? std_in = null,
                                     CancellationToken token = default) {
    return Bin.Run("git", args, dir, std_in, token);
  }
}
