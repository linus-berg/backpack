// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Globalization;
using System.Text;

namespace Collector.DockerArchive;

/// <summary>
///   A tar file made up on the fly from files and byte arrays, readable and
///   seekable without ever being written out. POSIX ustar headers; entries
///   larger than the 8 GiB ustar limit get a pax header with their size.
/// </summary>
internal sealed class TarStream : Stream {
  private const int C_BLOCK_ = 512;

  /* Largest size the 11 octal digits of a ustar header can hold. */
  private const long C_MAX_USTAR_SIZE_ = 8L * 1024 * 1024 * 1024 - 1;

  private readonly long length_;
  private readonly List<Segment> segments_;
  private FileStream? file_;
  private string? file_path_;
  private long position_;

  public TarStream(IEnumerable<OciArchive.Entry> entries, long length) {
    segments_ = Layout(entries);
    length_ = length;
    if (segments_.Count > 0 && segments_[^1].End != length) {
      throw new InvalidOperationException("The tar layout changed");
    }
  }

  public override bool CanRead => true;
  public override bool CanSeek => true;
  public override bool CanWrite => false;
  public override long Length => length_;

  public override long Position {
    get => position_;
    set => Seek(value, SeekOrigin.Begin);
  }

  /// <summary>The size of the tar file of these entries.</summary>
  public static long Measure(IEnumerable<OciArchive.Entry> entries) {
    List<Segment> segments = Layout(entries);
    return segments.Count == 0 ? 0 : segments[^1].End;
  }

  public override int Read(byte[] buffer, int offset, int count) {
    return Read(buffer.AsSpan(offset, count));
  }

  public override int Read(Span<byte> buffer) {
    int total = 0;
    while (buffer.Length > 0 && position_ < length_) {
      Segment segment = Find(position_);
      long within = position_ - segment.Start;
      int wanted = (int)Math.Min(buffer.Length, segment.End - position_);
      int read;
      if (segment.Content != null) {
        segment.Content.AsSpan((int)within, wanted).CopyTo(buffer);
        read = wanted;
      } else if (segment.Path != null) {
        read = ReadFile(segment, within, buffer[..wanted]);
      } else {
        buffer[..wanted].Clear();
        read = wanted;
      }

      position_ += read;
      total += read;
      buffer = buffer[read..];
    }

    return total;
  }

  public override long Seek(long offset, SeekOrigin origin) {
    long target = origin switch {
      SeekOrigin.Begin => offset,
      SeekOrigin.Current => position_ + offset,
      SeekOrigin.End => length_ + offset,
      _ => throw new ArgumentOutOfRangeException(nameof(origin))
    };
    if (target < 0) {
      throw new IOException("Cannot seek before the start of the archive");
    }

    position_ = target;
    return position_;
  }

  public override void Flush() {
  }

  public override void SetLength(long value) {
    throw new NotSupportedException();
  }

  public override void Write(byte[] buffer, int offset, int count) {
    throw new NotSupportedException();
  }

  protected override void Dispose(bool disposing) {
    if (disposing) {
      file_?.Dispose();
      file_ = null;
    }

    base.Dispose(disposing);
  }

  private int ReadFile(Segment segment, long within, Span<byte> buffer) {
    if (file_ == null || file_path_ != segment.Path) {
      file_?.Dispose();
      file_ = new FileStream(
        segment.Path!,
        FileMode.Open,
        FileAccess.Read,
        FileShare.Read,
        1024 * 1024
      );
      file_path_ = segment.Path;
      /* A file that changed after the layout was made would corrupt the
         archive. */
      if (file_.Length != segment.End - segment.Start) {
        throw new IOException($"{segment.Path} changed while being archived");
      }
    }

    if (file_.Position != within) {
      file_.Seek(within, SeekOrigin.Begin);
    }

    int read = file_.Read(buffer);
    if (read == 0) {
      throw new IOException($"{segment.Path} ended early");
    }

    return read;
  }

  private Segment Find(long position) {
    int low = 0;
    int high = segments_.Count - 1;
    while (low < high) {
      int middle = (low + high + 1) / 2;
      if (segments_[middle].Start <= position) {
        low = middle;
      } else {
        high = middle - 1;
      }
    }

    return segments_[low];
  }

  private static List<Segment> Layout(IEnumerable<OciArchive.Entry> entries) {
    List<Segment> segments = [];
    long position = 0;

    void Add(byte[]? content, string? path, long size) {
      if (size == 0) {
        return;
      }

      segments.Add(
        new Segment {
          Start = position,
          End = position + size,
          Content = content,
          Path = path
        }
      );
      position += size;
    }

    foreach (OciArchive.Entry entry in entries) {
      if (entry.Size > C_MAX_USTAR_SIZE_) {
        byte[] pax = PaxRecord(
          "size",
          entry.Size.ToString(CultureInfo.InvariantCulture)
        );
        Add(
          Header("PaxHeaders.0/" + entry.Name, pax.Length, 'x', entry.Mtime),
          null,
          C_BLOCK_
        );
        Add(pax, null, pax.Length);
        Add(null, null, Padding(pax.Length));
      }

      Add(
        Header(
          entry.Name,
          entry.Size,
          entry.IsDirectory ? '5' : '0',
          entry.Mtime
        ),
        null,
        C_BLOCK_
      );
      Add(entry.Content, entry.Path, entry.Size);
      Add(null, null, Padding(entry.Size));
    }

    /* End of archive: two zero blocks. */
    Add(null, null, 2 * C_BLOCK_);
    return segments;
  }

  private static long Padding(long size) {
    return (C_BLOCK_ - size % C_BLOCK_) % C_BLOCK_;
  }

  /// <summary>A pax record: "&lt;length&gt; &lt;key&gt;=&lt;value&gt;\n".</summary>
  private static byte[] PaxRecord(string key, string value) {
    string body = $" {key}={value}\n";
    int length = body.Length;
    /* The length counts its own digits. */
    while ((length.ToString(CultureInfo.InvariantCulture) + body).Length !=
           length) {
      length = (length.ToString(CultureInfo.InvariantCulture) + body).Length;
    }

    return Encoding.ASCII.GetBytes(
      length.ToString(CultureInfo.InvariantCulture) + body
    );
  }

  private static byte[] Header(string name, long size, char type, long mtime) {
    byte[] header = new byte[C_BLOCK_];
    byte[] name_bytes = Encoding.ASCII.GetBytes(name);
    if (name_bytes.Length > 100) {
      throw new ArgumentException($"Name too long for a tar header: {name}");
    }

    name_bytes.CopyTo(header, 0);
    /* rw-r--r--, folders rwxr-xr-x. */
    Octal(header, 100, 8, type == '5' ? 0x1ED : 0x1A4);
    Octal(header, 108, 8, 0);
    Octal(header, 116, 8, 0);
    /* A size beyond ustar's range is in the pax header before this one. */
    Octal(header, 124, 12, size > C_MAX_USTAR_SIZE_ ? 0 : size);
    Octal(header, 136, 12, Math.Max(0, mtime));
    header[156] = (byte)type;
    "ustar\0"u8.CopyTo(header.AsSpan(257));
    "00"u8.CopyTo(header.AsSpan(263));
    /* The checksum is computed with its own field as spaces. */
    header.AsSpan(148, 8).Fill((byte)' ');
    long sum = 0;
    foreach (byte b in header) {
      sum += b;
    }

    Octal(header, 148, 7, sum);
    header[155] = (byte)' ';
    return header;
  }

  /// <summary>
  ///   Writes a zero padded octal number and a terminating NUL into a field.
  /// </summary>
  private static void Octal(byte[] header, int offset, int width, long value) {
    string digits = Convert.ToString(value, 8).PadLeft(width - 1, '0');
    Encoding.ASCII.GetBytes(digits).CopyTo(header, offset);
    header[offset + width - 1] = 0;
  }

  private sealed class Segment {
    public required long Start { get; init; }
    public required long End { get; init; }
    public byte[]? Content { get; init; }
    public string? Path { get; init; }
  }
}