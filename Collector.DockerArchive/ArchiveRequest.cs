// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Collector.DockerArchive;

/// <summary>
///   One delivery of a collect request, kept across the attempts of the
///   consumer's retry pipeline.
/// </summary>
public sealed class ArchiveRequest {
  /// <summary>
  ///   Initializes a new instance of the <see cref="ArchiveRequest" /> class.
  /// </summary>
  /// <param name="location">The <c>docker-archive://</c> location.</param>
  /// <param name="force">Copy even if the archive is already stored.</param>
  /// <param name="redelivered">
  ///   MassTransit is handling the message again (a retry or a
  ///   redelivery), so an earlier delivery may have stored the archive.
  /// </param>
  public ArchiveRequest(string location, bool force, bool redelivered) {
    this.location = location;
    this.force = force;
    this.redelivered = redelivered;
  }

  /// <summary>
  ///   The <c>docker-archive://</c> location.
  /// </summary>
  public string location { get; }

  /// <summary>
  ///   Copy even if the archive is already stored. Only Force collect on a
  ///   direct-collect artifact sends it.
  /// </summary>
  public bool force { get; }

  /// <summary>
  ///   An earlier delivery of the message was handled.
  /// </summary>
  public bool redelivered { get; }

  /// <summary>
  ///   Attempts made so far for this delivery, including the current one.
  /// </summary>
  public int attempts { get; set; }

  /// <summary>
  ///   An attempt of this delivery stored the archive; a later attempt only
  ///   has to record its delta link.
  /// </summary>
  public bool stored { get; set; }

  /// <summary>
  ///   An earlier attempt or delivery may have stored the archive and then
  ///   failed before its delta link was written.
  /// </summary>
  public bool handled_before => redelivered || attempts > 1;
}
