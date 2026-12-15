// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Text;

namespace Core.Kernel.Git;

/// <summary>
///   The state a Collector.Git bundle brings a mirror to: every ref and what
///   HEAD points at. It travels inside the bundle, as a blob that the
///   bundle's <see cref="C_REF" /> ref points at, because the bundle's own
///   ref list only names refs whose commits the bundle carries: refs that
///   didn't change, were deleted, or now point at commits the other side
///   already has are missing from it.
/// </summary>
/// <remarks>
///   The text format, one item per line:
///   <code>
///   backpack-git-bundle 1
///   id 20261215T120000123Z
///   basis 20261208T110000000Z      (absent in a full bundle)
///   head refs/heads/main           (absent when HEAD isn't a symbolic ref)
///
///   &lt;object id&gt; &lt;ref name&gt;
///   ...
///   </code>
///   Unknown header lines are ignored, so later versions can add some.
/// </remarks>
public sealed class GitBundleManifest {
  /// <summary>
  ///   The bundle ref that points at the manifest blob. Collector.Git creates
  ///   it in its mirror only while it writes a bundle.
  /// </summary>
  public const string C_REF = "refs/backpack/bundle-manifest";

  private const string C_SIGNATURE_ = "backpack-git-bundle 1";

  /// <summary>
  ///   Initializes a new instance of the <see cref="GitBundleManifest" /> class.
  /// </summary>
  /// <param name="id">The bundle's ID, see <see cref="GitBundleName" />.</param>
  /// <param name="basis">
  ///   The ID of the bundle whose state this one was made against, or null
  ///   for a full bundle.
  /// </param>
  /// <param name="head">The ref HEAD points at, or null.</param>
  /// <param name="refs">Every ref, by name, with the object it points at.</param>
  public GitBundleManifest(string id, string? basis, string? head,
                           IReadOnlyDictionary<string, string> refs) {
    this.id = id;
    this.basis = basis;
    this.head = string.IsNullOrEmpty(head) ? null : head;
    this.refs = refs;
  }

  /// <summary>
  ///   The bundle's ID, also the suffix of its file name.
  /// </summary>
  public string id { get; }

  /// <summary>
  ///   The ID of the bundle whose state this one was made against: a mirror
  ///   in that state, or any later one, has everything this bundle leaves
  ///   out. Null for a full bundle.
  /// </summary>
  public string? basis { get; }

  /// <summary>
  ///   The ref HEAD points at, e.g. <c>refs/heads/main</c>, or null.
  /// </summary>
  public string? head { get; }

  /// <summary>
  ///   Every ref of the mirror, by name, with the object it points at.
  /// </summary>
  public IReadOnlyDictionary<string, string> refs { get; }

  /// <summary>
  ///   When the bundle was made, from its ID.
  /// </summary>
  public DateTime time => GitBundleName.ParseId(id);

  /// <summary>
  ///   Whether a mirror with these refs and HEAD is in this manifest's state.
  /// </summary>
  /// <param name="other_head">The mirror's HEAD target, or null.</param>
  /// <param name="other_refs">The mirror's refs.</param>
  /// <returns>True when both are the same.</returns>
  public bool HasState(string? other_head,
                       IReadOnlyDictionary<string, string> other_refs) {
    if ((string.IsNullOrEmpty(other_head) ? null : other_head) != head ||
        other_refs.Count != refs.Count) {
      return false;
    }

    foreach ((string name, string object_id) in refs) {
      if (!other_refs.TryGetValue(name, out string? other) ||
          other != object_id) {
        return false;
      }
    }

    return true;
  }

  /// <summary>
  ///   Writes the manifest in its text format.
  /// </summary>
  /// <returns>The manifest's text.</returns>
  public string Format() {
    StringBuilder text = new();
    text.Append(C_SIGNATURE_).Append('\n');
    text.Append("id ").Append(id).Append('\n');
    if (basis != null) {
      text.Append("basis ").Append(basis).Append('\n');
    }

    if (head != null) {
      text.Append("head ").Append(head).Append('\n');
    }

    text.Append('\n');
    foreach (string name in refs.Keys.Order(StringComparer.Ordinal)) {
      text.Append(refs[name]).Append(' ').Append(name).Append('\n');
    }

    return text.ToString();
  }

  /// <summary>
  ///   Reads a manifest written by <see cref="Format" />.
  /// </summary>
  /// <param name="text">The manifest's text.</param>
  /// <returns>The manifest.</returns>
  /// <exception cref="FormatException">The text isn't a manifest.</exception>
  public static GitBundleManifest Parse(string text) {
    string[] lines = text.Split('\n');
    if (lines.Length == 0 || lines[0] != C_SIGNATURE_) {
      throw new FormatException("Not a Backpack bundle manifest");
    }

    string? id = null;
    string? basis = null;
    string? head = null;
    int line = 1;
    for (; line < lines.Length && lines[line].Length > 0; line++) {
      string[] field = lines[line].Split(' ', 2);
      string value = field.Length > 1 ? field[1] : "";
      switch (field[0]) {
        case "id":
          id = value;
          break;
        case "basis":
          basis = value;
          break;
        case "head":
          head = value;
          break;
      }
    }

    if (id == null || !GitBundleName.IsId(id) ||
        (basis != null && !GitBundleName.IsId(basis))) {
      throw new FormatException("The manifest has no valid id");
    }

    Dictionary<string, string> refs = new(StringComparer.Ordinal);
    for (line++; line < lines.Length; line++) {
      if (lines[line].Length == 0) {
        continue;
      }

      string[] entry = lines[line].Split(' ', 2);
      if (entry.Length != 2 || entry[0].Length < 40 || entry[1].Length == 0) {
        throw new FormatException($"Invalid ref line: {lines[line]}");
      }

      refs[entry[1]] = entry[0];
    }

    return new GitBundleManifest(id, basis, head, refs);
  }
}
