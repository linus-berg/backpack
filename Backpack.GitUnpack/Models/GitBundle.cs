using Core.Kernel.Git;

namespace Backpack.GitUnpack.Models;

/// <summary>
///   A bundle file in the input directory,
///   <c>&lt;input&gt;/&lt;owner&gt;/&lt;repository&gt;@&lt;id&gt;</c>, or
///   <c>&lt;input&gt;/&lt;owner&gt;/&lt;repository&gt;</c> for a bundle from
///   before incremental bundles.
/// </summary>
public class GitBundle {
  public GitBundle(string filepath, string owner, string repo_root) {
    this.filepath = filepath;
    this.owner = owner;
    GitBundleName.Parse(
      Path.GetFileName(filepath),
      out string repository,
      out string? id
    );
    this.repository = repository;
    this.id = id;
    repository_dir = Path.Join(repo_root, owner, repository);
  }

  public string filepath { get; }

  /// <summary>
  ///   The bundle's directory relative to the input directory, e.g.
  ///   <c>github.com/linus-berg</c>.
  /// </summary>
  public string owner { get; }

  public string repository { get; }

  /// <summary>
  ///   The bundle's ID, or null for a bundle from before incremental
  ///   bundles, which carries the whole repository.
  /// </summary>
  public string? id { get; }

  /// <summary>
  ///   The bare mirror the bundle is applied to.
  /// </summary>
  public string repository_dir { get; }
}
