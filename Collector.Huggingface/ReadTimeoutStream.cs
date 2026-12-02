// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Collector.Huggingface;

/// <summary>
///   A forward-only stream over a download that gives up when no data arrives
///   for <c>timeout</c>, throwing <see cref="TimeoutException" />. HttpClient's
///   own timeout ends once the headers have arrived, so without this a server
///   that stops sending in the middle of a body holds the request forever.
///   Reads also stop when <c>token</c> is cancelled, even if the caller passes
///   no token of its own.
/// </summary>
public sealed class ReadTimeoutStream : Stream {
  private readonly Stream inner_;
  private readonly TimeSpan timeout_;
  private readonly CancellationToken token_;

  /// <summary>
  ///   Initializes a new instance of the <see cref="ReadTimeoutStream" /> class.
  /// </summary>
  /// <param name="inner">The download's body.</param>
  /// <param name="timeout">How long a single read may wait for data.</param>
  /// <param name="token">Cancels every read, e.g. when the message is cancelled.</param>
  public ReadTimeoutStream(Stream inner, TimeSpan timeout,
                           CancellationToken token = default) {
    inner_ = inner;
    timeout_ = timeout;
    token_ = token;
  }

  /// <inheritdoc />
  public override bool CanRead => true;

  /// <inheritdoc />
  public override bool CanSeek => false;

  /// <inheritdoc />
  public override bool CanWrite => false;

  /// <inheritdoc />
  public override long Length => throw new NotSupportedException();

  /// <inheritdoc />
  public override long Position {
    get => throw new NotSupportedException();
    set => throw new NotSupportedException();
  }

  /// <inheritdoc />
  public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
                                                 CancellationToken token =
                                                   default) {
    using CancellationTokenSource read =
      CancellationTokenSource.CreateLinkedTokenSource(token, token_);
    read.CancelAfter(timeout_);
    try {
      return await inner_.ReadAsync(buffer, read.Token);
    } catch (OperationCanceledException)
      when (!token.IsCancellationRequested && !token_.IsCancellationRequested) {
      throw new TimeoutException(
        $"no data received for {timeout_.TotalSeconds:N0} s"
      );
    }
  }

  /// <inheritdoc />
  public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
                                      CancellationToken token) {
    return ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
  }

  /// <inheritdoc />
  public override int Read(byte[] buffer, int offset, int count) {
    return ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter()
                                                      .GetResult();
  }

  /// <inheritdoc />
  public override void Flush() {
  }

  /// <inheritdoc />
  public override long Seek(long offset, SeekOrigin origin) {
    throw new NotSupportedException();
  }

  /// <inheritdoc />
  public override void SetLength(long value) {
    throw new NotSupportedException();
  }

  /// <inheritdoc />
  public override void Write(byte[] buffer, int offset, int count) {
    throw new NotSupportedException();
  }

  /// <inheritdoc />
  protected override void Dispose(bool disposing) {
    if (disposing) {
      inner_.Dispose();
    }

    base.Dispose(disposing);
  }

  /// <inheritdoc />
  public override async ValueTask DisposeAsync() {
    await inner_.DisposeAsync();
    await base.DisposeAsync();
  }
}
