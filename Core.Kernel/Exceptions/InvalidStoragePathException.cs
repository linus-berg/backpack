// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Core.Kernel.Exceptions;

/// <summary>
///   Thrown when a file's storage path override can't be used (see
///   <see cref="StoragePath" />). The message is meant for users and contains
///   nothing but the override and what is wrong with it.
/// </summary>
public class InvalidStoragePathException : ArgumentException {
  /// <summary>
  ///   Initializes a new instance of the <see cref="InvalidStoragePathException" /> class.
  /// </summary>
  /// <param name="storage_path">The rejected override.</param>
  /// <param name="problem">What is wrong with it.</param>
  public InvalidStoragePathException(string storage_path, string problem)
    : base(DescribeProblem(storage_path, problem)) {
    this.storage_path = storage_path;
  }

  /// <summary>
  ///   Gets the rejected override.
  /// </summary>
  public string storage_path { get; }

  /// <summary>
  ///   Builds the user-facing explanation for a rejected override.
  /// </summary>
  /// <param name="storage_path">The rejected override.</param>
  /// <param name="problem">What is wrong with it.</param>
  /// <returns>The message.</returns>
  public static string DescribeProblem(string storage_path, string problem) {
    return $"'{storage_path}' is not a valid storage path: {problem}.";
  }
}
