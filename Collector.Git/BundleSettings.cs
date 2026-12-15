// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Globalization;

namespace Collector.Git;

/// <summary>
///   How Collector.Git makes its bundles.
/// </summary>
public sealed class BundleSettings {
  /// <summary>
  ///   The environment variable that sets <see cref="window" />, in days.
  /// </summary>
  public const string C_WINDOW_VARIABLE = "BP_GIT_BUNDLE_WINDOW_DAYS";

  /// <summary>
  ///   The default <see cref="window" />, in days.
  /// </summary>
  public const double C_DEFAULT_WINDOW_DAYS = 7;

  /// <summary>
  ///   Initializes a new instance of the <see cref="BundleSettings" /> class.
  /// </summary>
  /// <param name="window_days">
  ///   The window in days, e.g. <c>7</c> or <c>0.5</c>; null or empty for
  ///   <see cref="C_DEFAULT_WINDOW_DAYS" />.
  /// </param>
  /// <exception cref="ArgumentException">
  ///   <paramref name="window_days" /> isn't a number of days of 0 or more.
  /// </exception>
  public BundleSettings(string? window_days) {
    double days = C_DEFAULT_WINDOW_DAYS;
    if (!string.IsNullOrWhiteSpace(window_days) &&
        (!double.TryParse(
           window_days.Trim(),
           NumberStyles.Float,
           CultureInfo.InvariantCulture,
           out days
         ) || !double.IsFinite(days) || days < 0 || days > 3650)) {
      throw new ArgumentException(
        $"{C_WINDOW_VARIABLE} must be a number of days from 0 to 3650, got '{window_days}'"
      );
    }

    window = TimeSpan.FromDays(days);
  }

  /// <summary>
  ///   How far back each bundle reaches: every bundle carries the changes
  ///   made since the newest state that was uploaded at least this long ago,
  ///   so any one of them brings a mirror up to date that missed bundles
  ///   for less than this long. Zero makes each bundle carry only what
  ///   changed since the previous one.
  /// </summary>
  public TimeSpan window { get; }

  /// <summary>
  ///   Reads the settings from the environment.
  /// </summary>
  /// <returns>The settings.</returns>
  /// <exception cref="ArgumentException">A setting is invalid.</exception>
  public static BundleSettings FromEnvironment() {
    return new BundleSettings(
      Environment.GetEnvironmentVariable(C_WINDOW_VARIABLE)
    );
  }
}
