// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Globalization;

namespace Core.Kernel.Git;

/// <summary>
///   Names of Collector.Git bundles: <c>&lt;repository&gt;@&lt;id&gt;</c>,
///   where the ID is the UTC time the bundle was made, e.g.
///   <c>backpack@20261215T120000123Z</c>. IDs sort in the order the bundles
///   were made. Bundles from before incremental bundles are named after the
///   repository alone.
/// </summary>
public static class GitBundleName {
  private const string C_ID_FORMAT_ = "yyyyMMdd'T'HHmmssfff'Z'";
  private const char C_SEPARATOR_ = '@';

  /// <summary>
  ///   The file name of a repository's bundle.
  /// </summary>
  /// <param name="repository">The repository's name.</param>
  /// <param name="id">The bundle's ID.</param>
  /// <returns>The file name.</returns>
  public static string Format(string repository, string id) {
    return $"{repository}{C_SEPARATOR_}{id}";
  }

  /// <summary>
  ///   Splits a bundle's file name into the repository and the ID.
  /// </summary>
  /// <param name="file_name">The file name, without a directory.</param>
  /// <param name="repository">The repository's name.</param>
  /// <param name="id">The bundle's ID, or null for a bundle named after the repository alone.</param>
  public static void Parse(string file_name, out string repository,
                           out string? id) {
    int separator = file_name.LastIndexOf(C_SEPARATOR_);
    if (separator > 0 && IsId(file_name[(separator + 1)..])) {
      repository = file_name[..separator];
      id = file_name[(separator + 1)..];
      return;
    }

    repository = file_name;
    id = null;
  }

  /// <summary>
  ///   The ID of a bundle made at <paramref name="now" />, later than
  ///   <paramref name="after" /> even if the clock is behind it, so that the
  ///   bundles of a repository never share an ID.
  /// </summary>
  /// <param name="now">The current time.</param>
  /// <param name="after">The ID of the repository's last bundle, if any.</param>
  /// <returns>The new ID.</returns>
  public static string NextId(DateTime now, string? after) {
    DateTime time = new(now.ToUniversalTime().Ticks / TimeSpan.TicksPerMillisecond *
                        TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
    if (after != null && TryParseId(after, out DateTime previous) &&
        time <= previous) {
      time = previous.AddMilliseconds(1);
    }

    return time.ToString(C_ID_FORMAT_, CultureInfo.InvariantCulture);
  }

  /// <summary>
  ///   Whether a string is a bundle ID.
  /// </summary>
  public static bool IsId(string value) {
    return TryParseId(value, out _);
  }

  /// <summary>
  ///   The time of a bundle ID.
  /// </summary>
  /// <exception cref="FormatException">The value isn't a bundle ID.</exception>
  public static DateTime ParseId(string id) {
    return TryParseId(id, out DateTime time)
             ? time
             : throw new FormatException($"Not a bundle id: {id}");
  }

  private static bool TryParseId(string value, out DateTime time) {
    return DateTime.TryParseExact(
      value,
      C_ID_FORMAT_,
      CultureInfo.InvariantCulture,
      DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
      out time
    );
  }
}
