// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Text;
using Core.Kernel;
using Core.Kernel.Git;

namespace Collector.Git;

/// <summary>
///   Reads a mirror's state and writes its bundles with git.
/// </summary>
public sealed class BundleWriter {
  private readonly ILogger logger_;

  /// <summary>
  ///   Initializes a new instance of the <see cref="BundleWriter" /> class.
  /// </summary>
  /// <param name="logger">Logs what git reports.</param>
  public BundleWriter(ILogger logger) {
    logger_ = logger;
  }

  /// <summary>
  ///   Reads every ref of a mirror and what HEAD points at.
  /// </summary>
  /// <param name="mirror">The mirror's directory.</param>
  /// <param name="token">Cancels git.</param>
  /// <returns>HEAD's target (null when it isn't a symbolic ref) and the refs.</returns>
  /// <exception cref="InvalidOperationException">git failed.</exception>
  public async Task<(string? head, Dictionary<string, string> refs)>
    ReadState(string mirror, CancellationToken token) {
    BinResult listed = await Git(
                         mirror,
                         args => args.Add("for-each-ref")
                                     .Add("--format=%(objectname) %(refname)"),
                         token: token
                       );
    if (!listed.success) {
      throw new InvalidOperationException(
        $"git for-each-ref failed in {mirror}: {listed.std_err.Trim()}"
      );
    }

    Dictionary<string, string> refs = new(StringComparer.Ordinal);
    foreach (string line in Lines(listed.std_out)) {
      string[] entry = line.Split(' ', 2);
      /* A manifest ref left behind by a run that didn't finish. */
      if (entry.Length == 2 && entry[1] != GitBundleManifest.C_REF) {
        refs[entry[1]] = entry[0];
      }
    }

    BinResult head = await Git(
                       mirror,
                       args => args.Add("symbolic-ref").Add("-q").Add("HEAD"),
                       token: token
                     );
    return (head.success ? head.std_out.Trim() : null, refs);
  }

  /// <summary>
  ///   Writes a bundle that brings a mirror in the state of
  ///   <paramref name="basis" />, or in any later state the bundles since
  ///   then left it in, to the state of <paramref name="manifest" />. It
  ///   holds the objects of the refs that differ from the basis, minus what
  ///   the basis already reaches, and the manifest. Without a basis it holds
  ///   every object.
  /// </summary>
  /// <param name="mirror">The mirror's directory.</param>
  /// <param name="file">The bundle file to write.</param>
  /// <param name="manifest">The state the bundle brings a mirror to.</param>
  /// <param name="basis">The state it is made against, or null for a full bundle.</param>
  /// <param name="token">Cancels git.</param>
  /// <returns>True when the bundle was written.</returns>
  public async Task<bool> Write(string mirror, string file,
                                GitBundleManifest manifest,
                                GitBundleManifest? basis,
                                CancellationToken token) {
    BinResult blob = await Git(
                       mirror,
                       args => args.Add("hash-object").Add("-w").Add("--stdin"),
                       manifest.Format(),
                       token
                     );
    if (!blob.success) {
      logger_.LogWarning("{Mirror}: Could not store the bundle manifest: {Error}", mirror, blob.std_err.Trim());
      return false;
    }

    /* The manifest gets a ref only while the bundle is written: a bundle's
       objects are what its refs reach. A run that doesn't get to remove it
       leaves it to the next fetch, which prunes every ref upstream lacks. */
    BinResult created = await Git(
                          mirror,
                          args => args.Add("update-ref")
                                      .Add(GitBundleManifest.C_REF)
                                      .Add(blob.std_out.Trim()),
                          token: token
                        );
    if (!created.success) {
      logger_.LogWarning("{Mirror}: Could not create {Ref}: {Error}", mirror, GitBundleManifest.C_REF, created.std_err.Trim());
      return false;
    }

    try {
      string revisions = await Revisions(mirror, manifest, basis, token);
      BinResult bundled = await Git(
                            mirror,
                            args => args.Add("bundle")
                                        .Add("create")
                                        .Add("-q")
                                        .Add(file)
                                        .Add("--stdin"),
                            revisions,
                            token
                          );
      if (!bundled.success) {
        logger_.LogWarning("{Mirror}: git bundle create failed: {Error}", mirror, bundled.std_err.Trim());
        return false;
      }

      /* git warns about every ref whose commit the basis already has (a
         branch created on an old commit); the manifest still names it. */
      logger_.LogDebug("{Mirror}: {Output}", mirror, bundled.std_err.Trim());
      return true;
    } finally {
      /* Not cancelled with the request, or the ref would stay behind. */
      await Git(
        mirror,
        args => args.Add("update-ref").Add("-d").Add(GitBundleManifest.C_REF)
      );
    }
  }

  /// <summary>
  ///   The revisions for <c>git bundle create --stdin</c>: the manifest ref,
  ///   the refs that differ from the basis, and the basis's objects to leave
  ///   out. Basis objects this mirror no longer has (pruned after a force
  ///   push) are skipped, which only makes the bundle larger.
  /// </summary>
  private async Task<string> Revisions(string mirror,
                                       GitBundleManifest manifest,
                                       GitBundleManifest? basis,
                                       CancellationToken token) {
    StringBuilder revisions = new();
    revisions.Append(GitBundleManifest.C_REF).Append('\n');
    foreach ((string name, string object_id) in manifest.refs) {
      if (basis == null || !basis.refs.TryGetValue(name, out string? old) ||
          old != object_id) {
        revisions.Append(name).Append('\n');
      }
    }

    if (basis == null) {
      /* Lets git clone --mirror <bundle> by hand pick the default branch, as
         it did with the bundles before incremental ones. */
      if (manifest.head != null && manifest.refs.ContainsKey(manifest.head)) {
        revisions.Append("HEAD\n");
      }

      return revisions.ToString();
    }

    if (basis.refs.Count == 0) {
      return revisions.ToString();
    }

    string objects = string.Join('\n', basis.refs.Values.Distinct()) + "\n";
    BinResult present = await Git(
                          mirror,
                          args => args.Add("cat-file").Add("--batch-check"),
                          objects,
                          token
                        );
    if (!present.success) {
      throw new InvalidOperationException(
        $"git cat-file failed in {mirror}: {present.std_err.Trim()}"
      );
    }

    /* "<id> <type> <size>" for objects it has, "<id> missing" otherwise. */
    foreach (string line in Lines(present.std_out)) {
      string[] entry = line.Split(' ');
      if (entry.Length == 3) {
        revisions.Append('^').Append(entry[0]).Append('\n');
      }
    }

    return revisions.ToString();
  }

  private static Task<BinResult> Git(string mirror,
                                     Action<CliWrap.Builders.ArgumentsBuilder>
                                       args,
                                     string? std_in = null,
                                     CancellationToken token = default) {
    return Bin.Run("git", args, mirror, std_in, token);
  }

  private static IEnumerable<string> Lines(string text) {
    return text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
  }
}
