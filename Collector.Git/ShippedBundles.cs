// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using Core.Kernel.Git;

namespace Collector.Git;

/// <summary>
///   The manifests of a mirror's uploaded bundles, kept in
///   <c>&lt;mirror&gt;/backpack-bundles/&lt;id&gt;</c>, from the basis of the
///   last bundle on. They decide what the next bundle can leave out. They
///   live in the mirror so that a mirror cloned again starts over with a
///   full bundle.
/// </summary>
public sealed class ShippedBundles {
  private const string C_DIRECTORY_ = "backpack-bundles";
  private const string C_PARTIAL_SUFFIX_ = ".partial";

  private readonly string dir_;
  private readonly List<GitBundleManifest> manifests_;

  private ShippedBundles(string dir, List<GitBundleManifest> manifests) {
    dir_ = dir;
    manifests_ = manifests;
  }

  /// <summary>
  ///   The manifest of the last uploaded bundle, or null if there is none.
  /// </summary>
  public GitBundleManifest? newest => manifests_.LastOrDefault();

  /// <summary>
  ///   Reads a mirror's manifests. Files that can't be read are logged and
  ///   left out, which only makes the next bundle larger.
  /// </summary>
  /// <param name="mirror">The mirror's directory.</param>
  /// <param name="logger">Logs unreadable files.</param>
  /// <returns>The manifests, oldest first.</returns>
  public static ShippedBundles Load(string mirror, ILogger logger) {
    string dir = Path.Join(mirror, C_DIRECTORY_);
    List<GitBundleManifest> manifests = new();
    if (Directory.Exists(dir)) {
      foreach (string file in Directory.GetFiles(dir)) {
        string name = Path.GetFileName(file);
        if (!GitBundleName.IsId(name)) {
          continue;
        }

        try {
          GitBundleManifest manifest =
            GitBundleManifest.Parse(File.ReadAllText(file));
          if (manifest.id == name) {
            manifests.Add(manifest);
            continue;
          }

          logger.LogWarning("{File} has the manifest of {Id}; ignoring it", file, manifest.id);
        } catch (Exception e) when (e is IOException or FormatException) {
          logger.LogWarning("Ignoring unreadable bundle manifest {File}: {Error}", file, e.Message);
        }
      }
    }

    manifests.Sort((a, b) => string.CompareOrdinal(a.id, b.id));
    return new ShippedBundles(dir, manifests);
  }

  /// <summary>
  ///   The manifest the next bundle is made against: the newest one at least
  ///   <paramref name="window" /> old, or while none is that old, the oldest
  ///   one kept. A mirror that applied any bundle from it on has everything
  ///   the next bundle leaves out.
  /// </summary>
  /// <param name="now">The current time.</param>
  /// <param name="window">How far back bundles reach.</param>
  /// <returns>The manifest, or null if no bundle was uploaded yet.</returns>
  public GitBundleManifest? SelectBasis(DateTime now, TimeSpan window) {
    DateTime cutoff = now - window;
    GitBundleManifest? basis = manifests_.FirstOrDefault();
    foreach (GitBundleManifest manifest in manifests_) {
      if (manifest.time <= cutoff) {
        basis = manifest;
      }
    }

    return basis;
  }

  /// <summary>
  ///   Whether every bundle uploaded from <paramref name="basis" /> on left
  ///   its mirror in the given state. Then whichever of them a mirror on the
  ///   other side applied last, it is already in that state and a new bundle
  ///   would bring nothing. Comparing with the last bundle alone isn't
  ///   enough: if it undid an earlier change (a branch created, then
  ///   deleted) and was lost, the mirror still has the change.
  /// </summary>
  /// <param name="basis">The basis of the next bundle.</param>
  /// <param name="head">The mirror's HEAD target, or null.</param>
  /// <param name="refs">The mirror's refs.</param>
  /// <returns>True when nothing needs to be sent.</returns>
  public bool AllHaveState(GitBundleManifest basis, string? head,
                           IReadOnlyDictionary<string, string> refs) {
    return manifests_
           .Where(m => string.CompareOrdinal(m.id, basis.id) >= 0)
           .All(m => m.HasState(head, refs));
  }

  /// <summary>
  ///   Records an uploaded bundle, and forgets the manifests older than the
  ///   basis the next bundle can have at the earliest.
  /// </summary>
  /// <param name="manifest">The uploaded bundle's manifest.</param>
  /// <param name="earliest_basis">
  ///   The basis selected for this bundle by the window (also when the
  ///   bundle was made in full instead), or null.
  /// </param>
  public void Record(GitBundleManifest manifest,
                     GitBundleManifest? earliest_basis) {
    Directory.CreateDirectory(dir_);
    string file = Path.Join(dir_, manifest.id);
    string partial = file + C_PARTIAL_SUFFIX_;
    File.WriteAllText(partial, manifest.Format());
    File.Move(partial, file, true);
    manifests_.Add(manifest);

    foreach (string existing in Directory.GetFiles(dir_)) {
      string name = Path.GetFileName(existing);
      bool superseded = earliest_basis != null && GitBundleName.IsId(name) &&
                        string.CompareOrdinal(name, earliest_basis.id) < 0;
      if (superseded || name.EndsWith(C_PARTIAL_SUFFIX_)) {
        File.Delete(existing);
      }
    }

    manifests_.RemoveAll(
      m => earliest_basis != null &&
           string.CompareOrdinal(m.id, earliest_basis.id) < 0
    );
  }
}
