using System.Text;

namespace Backpack.GitUnpack.Models;

/// <summary>
///   The header of a git bundle file (see <c>gitformat-bundle</c>): the
///   commits the receiving repository must already have, and the refs the
///   bundle carries.
/// </summary>
public sealed class BundleHeader {
  private BundleHeader(IReadOnlyList<string> prerequisites,
                       IReadOnlyList<(string id, string name)> refs) {
    this.prerequisites = prerequisites;
    this.refs = refs;
  }

  /// <summary>
  ///   The commits the receiving repository must already have.
  /// </summary>
  public IReadOnlyList<string> prerequisites { get; }

  /// <summary>
  ///   The refs the bundle carries, with the objects they point at.
  /// </summary>
  public IReadOnlyList<(string id, string name)> refs { get; }

  /// <summary>
  ///   Reads the header of a bundle file.
  /// </summary>
  /// <param name="path">The bundle file.</param>
  /// <returns>The header, or null if the file isn't a bundle or ends inside the header.</returns>
  public static BundleHeader? Read(string path) {
    using FileStream stream = File.OpenRead(path);
    if (ReadLine(stream) is not ("# v2 git bundle" or "# v3 git bundle")) {
      return null;
    }

    List<string> prerequisites = new();
    List<(string id, string name)> refs = new();
    while (ReadLine(stream) is { } line) {
      if (line.Length == 0) {
        return new BundleHeader(prerequisites, refs);
      }

      if (line.StartsWith('@')) {
        /* A v3 capability, e.g. @object-format=sha1. */
        continue;
      }

      if (line.StartsWith('-')) {
        prerequisites.Add(line[1..].Split(' ', 2)[0]);
        continue;
      }

      string[] entry = line.Split(' ', 2);
      if (entry.Length != 2) {
        return null;
      }

      refs.Add((entry[0], entry[1]));
    }

    return null;
  }

  /// <summary>
  ///   Reads a line byte by byte, so that nothing of the pack after the
  ///   header is read.
  /// </summary>
  /// <returns>The line without its newline, or null at the end of the file.</returns>
  private static string? ReadLine(Stream stream) {
    List<byte> line = new();
    int b;
    while ((b = stream.ReadByte()) != -1) {
      if (b == '\n') {
        return Encoding.UTF8.GetString(line.ToArray());
      }

      line.Add((byte)b);
    }

    return null;
  }
}
