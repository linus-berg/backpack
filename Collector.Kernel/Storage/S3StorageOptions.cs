// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Collector.Kernel.Storage;

/// <summary>
///   Where <see cref="S3Storage" /> connects to: the BP_S3_* settings.
/// </summary>
public sealed class S3StorageOptions {
  /// <summary>
  ///   <c>host:port</c>. <c>https://</c> in front uses TLS; a bare
  ///   <c>host:port</c> or <c>http://</c> uses plain HTTP.
  /// </summary>
  public required string endpoint { get; init; }

  /// <summary>
  ///   The access key ID.
  /// </summary>
  public required string access_key { get; init; }

  /// <summary>
  ///   The secret access key.
  /// </summary>
  public required string secret_key { get; init; }

  /// <summary>
  ///   The session token of temporary credentials (STS, SSO); empty for an
  ///   access key of an IAM user or a self-hosted server.
  /// </summary>
  public string session_token { get; init; } = string.Empty;

  /// <summary>
  ///   The bucket every object goes to.
  /// </summary>
  public required string bucket { get; init; }

  /// <summary>
  ///   The region requests are signed for, and the bucket is created in. May
  ///   be empty: AWS endpoints then use the region named in their host name,
  ///   any other server gets <c>us-east-1</c>.
  /// </summary>
  public string region { get; init; } = string.Empty;

  /// <summary>
  ///   Create the bucket before the first storage call if it doesn't exist.
  /// </summary>
  public bool auto_create_bucket { get; init; }

  /// <summary>
  ///   Print every S3 request and its response status (and error body) to
  ///   stdout.
  /// </summary>
  public bool tracing { get; init; }
}
