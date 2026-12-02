// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Collector.Kernel.Storage;

/// <summary>
///   An object in the bucket, as S3 describes it.
/// </summary>
public sealed class FileSpec {
  /// <summary>
  ///   The object's key.
  /// </summary>
  public required string path { get; init; }

  /// <summary>
  ///   The size in bytes.
  /// </summary>
  public long size { get; init; }

  /// <summary>
  ///   When the object was last written, in UTC.
  /// </summary>
  public DateTime modified { get; init; }

  /// <summary>
  ///   S3's ETag, without quotes. Only an MD5 of the content for objects that
  ///   were uploaded in a single part.
  /// </summary>
  public string? etag { get; init; }

  /// <summary>
  ///   The user metadata stored with the object, keyed without the
  ///   <c>x-amz-meta-</c> prefix. S3 lower-cases the names, so lookups ignore
  ///   case.
  /// </summary>
  public IReadOnlyDictionary<string, string> metadata { get; init; } =
    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}
