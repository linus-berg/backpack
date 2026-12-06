// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;
using System.Text;
using Core.Kernel.Exceptions;

namespace Core.Kernel;

/// <summary>
///   Rules for a file's storage path override
///   (<see cref="Models.ArtifactFile.storage_path" />,
///   <see cref="Messages.ArtifactCollectRequest.storage_path" />): the file is
///   stored at <c>&lt;module&gt;/&lt;storage_path&gt;</c> instead of the key
///   derived from its URL. The path is used as written, so it has to be a
///   plain relative path: one that stays inside the module and means the same
///   to S3 as to whatever later copies the objects onto a file system.
/// </summary>
public static class StoragePath {
  /// <summary>
  ///   The longest object key S3 accepts, in UTF-8 bytes.
  /// </summary>
  public const int C_MAX_KEY_BYTES = 1024;

  /* Every stored file may also get a delta link,
     delta/<module>/<yyyy_MM_dd>/<storage_path>, which is the longest key
     written for it. "delta/" + "/" + "yyyy_MM_dd" + "/". */
  private const int C_DELTA_LINK_OVERHEAD_ = 18;

  /// <summary>
  ///   True when an override is given. Null and empty both mean none.
  /// </summary>
  /// <param name="storage_path">The override, if any.</param>
  /// <returns>True when the file is to be stored at the override.</returns>
  public static bool IsSet([NotNullWhen(true)] string? storage_path) {
    return !string.IsNullOrEmpty(storage_path);
  }

  /// <summary>
  ///   True when two overrides store a file at the same place. Null and empty
  ///   are the same (no override), so a processor that sends <c>""</c> does
  ///   not make a stored artifact without the field look changed.
  /// </summary>
  /// <param name="a">One override.</param>
  /// <param name="b">The other override.</param>
  /// <returns>True when they are equal.</returns>
  public static bool AreEqual(string? a, string? b) {
    return IsSet(a) ? a == b : !IsSet(b);
  }

  /// <summary>
  ///   Checks an override without throwing.
  /// </summary>
  /// <param name="storage_path">The override to check.</param>
  /// <param name="module">The module it is stored in.</param>
  /// <param name="problem">What is wrong with it, when it is invalid.</param>
  /// <returns>True when the override can be used.</returns>
  public static bool TryValidate(string storage_path, string module,
                                 [NotNullWhen(false)] out string? problem) {
    problem = Check(storage_path, module);
    return problem == null;
  }

  /// <summary>
  ///   Checks an override.
  /// </summary>
  /// <param name="storage_path">The override to check.</param>
  /// <param name="module">The module it is stored in.</param>
  /// <exception cref="InvalidStoragePathException">It can't be used.</exception>
  public static void Validate(string storage_path, string module) {
    if (!TryValidate(storage_path, module, out string? problem)) {
      throw new InvalidStoragePathException(storage_path, problem);
    }
  }

  private static string? Check(string storage_path, string module) {
    if (string.IsNullOrWhiteSpace(storage_path)) {
      return "it is blank";
    }

    if (storage_path.StartsWith('/')) {
      return "it must be relative to the module, without a leading /";
    }

    /* S3Storage.NormalizePath turns \ into /, so ..\ would become ../ after
       the checks below. */
    if (storage_path.Contains('\\')) {
      return "it contains a backslash; separate folders with /";
    }

    if (storage_path.Any(char.IsControl)) {
      return "it contains a control character";
    }

    foreach (string segment in storage_path.Split('/')) {
      if (segment.Length == 0) {
        return "it contains an empty folder name (// or a trailing /)";
      }

      if (segment is "." or "..") {
        return "it contains . or .. as a folder name";
      }
    }

    int key_bytes = Encoding.UTF8.GetByteCount(module) +
                    Encoding.UTF8.GetByteCount(storage_path) +
                    C_DELTA_LINK_OVERHEAD_;
    if (key_bytes > C_MAX_KEY_BYTES) {
      return $"its delta link key would be {key_bytes} bytes, " +
             $"longer than the {C_MAX_KEY_BYTES} bytes S3 allows";
    }

    return null;
  }
}
