// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using Core.Kernel;

namespace Backpack.Tester.Tests;

/// <summary>
///   Prints the S3 connection configuration.
/// </summary>
public static class S3Test {
  /// <summary>
  ///   Prints the S3 region, endpoint and bucket from the BP_S3_* variables.
  /// </summary>
  public static Task Run() {
    Console.WriteLine("=== S3 Test ===");
    Console.WriteLine(
      $"Region:   {Configuration.GetBackpackVariable(CoreVariables.BP_S3_REGION)}"
    );
    Console.WriteLine(
      $"Endpoint: {Configuration.GetBackpackVariable(CoreVariables.BP_S3_ENDPOINT)}"
    );
    Console.WriteLine(
      $"Bucket:   {Configuration.GetBackpackVariable(CoreVariables.BP_S3_BUCKET)}"
    );
    Console.WriteLine("=== S3 Test Complete ===");
    return Task.CompletedTask;
  }
}
