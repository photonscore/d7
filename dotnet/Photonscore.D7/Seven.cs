// Copyright (c) 2026 Photonscore GmbH
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using Microsoft.Win32.SafeHandles;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;

namespace Photonscore.D7;

/// <summary>
/// A dataset's element type, as the header's table of contents numbers
/// it: <c>TypeCode</c> in <c>seven.proto</c>.
/// </summary>
internal enum SevenType : byte {
  /// <summary><c>sbyte</c>, code 0.</summary>
  Int8,
  /// <summary><c>short</c>, code 1.</summary>
  Int16,
  /// <summary><c>int</c>, code 2.</summary>
  Int32,
  /// <summary><c>long</c>, code 3.</summary>
  Int64,
  /// <summary><c>byte</c>, code 4.</summary>
  UInt8,
  /// <summary><c>ushort</c>, code 5.</summary>
  UInt16,
  /// <summary><c>uint</c>, code 6.</summary>
  UInt32,
  /// <summary><c>ulong</c>, code 7.</summary>
  UInt64,
  /// <summary><c>float</c>, code 8.</summary>
  Single,
  /// <summary><c>double</c>, code 9.</summary>
  Double,
}

/// <summary>
/// The format's framing and its protobuf wire primitives, for reading.
/// </summary>
/// <remarks>
/// <para>
/// A seven file is a log of entries in blocks of 16,384 bytes. An entry
/// is stored as fragments, none crossing a block, each behind a two-byte
/// little-endian header: bits 0 to 13 are the fragment's length, bit 14
/// marks the entry's last fragment and bit 15 its first. A block with one
/// byte left is padded with a zero.
/// </para>
/// <para>
/// An entry is a protobuf message, <c>FileEntry</c> in
/// <c>seven.proto</c>, that holds a header, a page of data, an index or
/// the epilogue. This class parses the wire form by hand: no protobuf
/// runtime is involved.
/// </para>
/// </remarks>
internal static unsafe class Seven {
  /// <summary>A block's size in bytes.</summary>
  public const int Block = 0x4000;

  /// <summary>
  /// The mask that takes an offset's place in its block, and a fragment
  /// header's length.
  /// </summary>
  public const int BlockMask = 0x3FFF;

  /// <summary>The header bit of an entry's first fragment.</summary>
  public const int FragmentBegin = 0x8000;

  /// <summary>The header bit of an entry's last fragment.</summary>
  public const int FragmentEnd = 0x4000;

  /// <summary>The longest entry the format allows, 16 MB.</summary>
  public const int MaxEntry = 16 << 20;

  /// <summary>
  /// A page's size where the header names none, 16 KB of values.
  /// </summary>
  public const int DefaultBytesPerPage = 16 << 10;

  /// <summary>The signature every header carries.</summary>
  public const string HeaderSignature = "D7 Photons Data";

  /// <summary>The signature every epilogue carries.</summary>
  public const string EpilogueSignature = "End of D7 Photons Data File";

  /// <summary>
  /// The attribute, key and value alike, that marks an index as a part
  /// of the global index. It is the format's, never a user's.
  /// </summary>
  public const string GlobalIndexAttribute = "tnVQlJA4HJWz62GElZ20ZVgf6ac";

  /// <summary>
  /// What an entry holds: the field number of <c>FileEntry</c>'s oneof.
  /// </summary>
  public enum Kind {
    /// <summary>None of the four.</summary>
    None,
    /// <summary>The header, the file's first entry.</summary>
    Header,
    /// <summary>A page of one dataset.</summary>
    Data,
    /// <summary>A running index or a part of the global one.</summary>
    Index,
    /// <summary>The epilogue, the file's last entry.</summary>
    Epilogue,
  }

  /// <summary>
  /// Finds the first entry whose first fragment begins at or after an
  /// offset, and puts its fragments together.
  /// </summary>
  /// <remarks>
  /// The bytes searched are a window of the file held in memory. An
  /// entry of one fragment is returned in place, a pointer into the
  /// window; a longer one is copied, fragment by fragment, to the start
  /// of <paramref name="buf"/>, which grows as needed.
  /// </remarks>
  /// <param name="src">The window's bytes.</param>
  /// <param name="srcLen">The window's length.</param>
  /// <param name="srcBase">The file offset of the window's start.</param>
  /// <param name="offset">
  /// Where to look from, a file offset inside the window.
  /// </param>
  /// <param name="buf">Where an entry of several fragments goes.</param>
  /// <param name="data">
  /// The entry where it lies in the window, or null when it was copied
  /// to <paramref name="buf"/>.
  /// </param>
  /// <param name="next">
  /// The file offset after the entry. When the window ends first, the
  /// offset to read the file from to get the whole entry.
  /// </param>
  /// <param name="begin">
  /// The file offset of the entry's first fragment header, or -1 when
  /// none was found.
  /// </param>
  /// <returns>
  /// The entry's length, or -1 when the window ends before the entry
  /// does.
  /// </returns>
  /// <exception cref="InvalidDataException">
  /// The fragments are not a log's: one crosses its block, a second
  /// first fragment comes inside an entry, or the entry passes 16 MB.
  /// </exception>
  public static int ReadEntry(
      byte* src, long srcLen, long srcBase, long offset, ref byte[] buf,
      out byte* data, out long next, out long begin) {
    // p walks the window, inBlock is its place in the file's block
    long p = offset - srcBase;
    int inBlock = (int)(offset & BlockMask);
    begin = -1;
    int n = 0;
    data = null;
    while (n < MaxEntry) {
      long at = p;
      // One byte left in a block is padding: no header fits there
      if (Block - inBlock == 1) { p++; inBlock = 0; }
      if (srcLen - p < 2) {
        // The window ends: ask for it again from the entry's start, or
        // from here when no entry has begun
        next = begin >= 0 ? begin : srcBase + at;
        return -1;
      }
      int h = src[p] | (src[p + 1] << 8);
      p += 2;
      inBlock = (inBlock + 2) & BlockMask;
      bool first = (h & FragmentBegin) != 0, last = (h & FragmentEnd) != 0;
      int len = h & BlockMask;
      if (begin >= 0 && first) {
        throw new InvalidDataException(
          $"a fragment begins inside the entry at {begin}");
      }
      if (inBlock + len > Block) {
        throw new InvalidDataException(
          $"a fragment crosses the block at {srcBase + p - 2}");
      }
      inBlock = (inBlock + len) & BlockMask;
      // Before the entry begins, a fragment is the rest of an earlier
      // entry: the offset pointed into its middle, so it is skipped
      if (begin < 0 && !first) { p += Math.Min(srcLen - p, len); continue; }
      if (begin < 0)
        begin = srcBase + p - 2;
      if (srcLen - p < len) { next = begin; return -1; }
      // An entry in one fragment needs no copy
      if (first && last) {
        data = src + p;
        next = srcBase + p + len;
        return len;
      }
      if (n + len > buf.Length) {
        Array.Resize(ref buf, Math.Max(buf.Length * 2, n + len));
      }
      new ReadOnlySpan<byte>(src + p, len).CopyTo(buf.AsSpan(n));
      n += len;
      p += len;
      if (last) { next = srcBase + p; return n; }
    }
    throw new InvalidDataException($"the entry at {begin} runs to 16 MB");
  }

  /// <summary>
  /// Finds which of the four messages an entry holds, and where.
  /// </summary>
  /// <param name="p">The entry's first byte.</param>
  /// <param name="len">The entry's length.</param>
  /// <param name="message">The message's first byte.</param>
  /// <param name="end">The byte after the message.</param>
  /// <returns>
  /// The kind of the message, <see cref="Kind.None"/> when the entry
  /// holds none.
  /// </returns>
  /// <exception cref="InvalidDataException">
  /// The entry is not well-formed protobuf.
  /// </exception>
  public static Kind Payload(
      byte* p, int len, out byte* message, out byte* end) {
    byte* e = p + len;
    var kind = Kind.None;
    message = end = null;
    while (p < e) {
      ulong tag = Varint(ref p, e);
      // A tag is the field number above three bits of wire type; the
      // four messages are fields 1 to 4, length-delimited (type 2). As
      // in protobuf, the last one given wins and unknown fields pass.
      if ((tag & 7) == 2 && tag >> 3 is >= 1 and <= 4) {
        byte* m = Len(ref p, e);
        kind = (Kind)(tag >> 3);
        message = p;
        end = m;
        p = m;
      } else {
        Skip(ref p, e, tag);
      }
    }
    return kind;
  }

  /// <summary>
  /// Reads a varint: seven bits a byte, the low ones first, the high bit
  /// set on every byte but the last.
  /// </summary>
  /// <param name="p">Where it begins; moved past it.</param>
  /// <param name="end">The end of the message it is in.</param>
  /// <returns>The value.</returns>
  /// <exception cref="InvalidDataException">
  /// It runs past <paramref name="end"/> or over ten bytes.
  /// </exception>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static ulong Varint(ref byte* p, byte* end) {
    ulong v = 0;
    for (int shift = 0; shift < 64; shift += 7) {
      if (p >= end)
        TooShort();
      byte b = *p++;
      v |= (ulong)(b & 0x7F) << shift;
      if (b < 0x80)
        return v;
    }
    throw new InvalidDataException("a varint longer than ten bytes");
  }

  /// <summary>
  /// Reads the length of a length-delimited field and returns the
  /// field's end.
  /// </summary>
  /// <remarks>
  /// Written as a method because <c>p + Varint(ref p, end)</c> is wrong:
  /// C# reads the left <c>p</c> before the call moves it.
  /// </remarks>
  /// <param name="p">
  /// Where the length begins; moved to the field's first byte.
  /// </param>
  /// <param name="end">The end of the message the field is in.</param>
  /// <returns>The byte after the field.</returns>
  /// <exception cref="InvalidDataException">
  /// The field runs past <paramref name="end"/>.
  /// </exception>
  public static byte* Len(ref byte* p, byte* end) {
    ulong l = Varint(ref p, end);
    if (l > (ulong)(end - p))
      TooShort();
    return p + (long)l;
  }

  /// <summary>
  /// Undoes protobuf's zigzag: 0, 1, 2, 3 are 0, -1, 1, -2, so that small
  /// values of either sign take few bytes.
  /// </summary>
  /// <param name="v">The value as stored.</param>
  /// <returns>The signed value.</returns>
  public static long ZigZag(ulong v) => (long)(v >> 1) ^ -(long)(v & 1);

  /// <summary>Passes a field this reader does not know.</summary>
  /// <param name="p">The byte after the field's tag; moved past it.</param>
  /// <param name="end">The end of the message the field is in.</param>
  /// <param name="tag">The field's tag, whose low three bits say how it
  /// is stored.</param>
  /// <exception cref="InvalidDataException">
  /// The field runs past <paramref name="end"/>, or its wire type is one
  /// protobuf no longer writes.
  /// </exception>
  public static void Skip(ref byte* p, byte* end, ulong tag) {
    switch ((int)(tag & 7)) {
      case 0:   // a varint
        Varint(ref p, end);
        break;
      case 1:   // eight bytes
        if (end - p < 8)
          TooShort();
        p += 8;
        break;
      case 2:   // a length, then that many bytes
        p = Len(ref p, end);
        break;
      case 5:   // four bytes
        if (end - p < 4)
          TooShort();
        p += 4;
        break;
      default:
        throw new InvalidDataException($"wire type {tag & 7}");
    }
  }

  /// <summary>Reads a string field: a length, then UTF-8.</summary>
  /// <param name="p">Where the length begins; moved past the string.</param>
  /// <param name="end">The end of the message the field is in.</param>
  /// <returns>The string.</returns>
  /// <exception cref="InvalidDataException">
  /// The field runs past <paramref name="end"/>.
  /// </exception>
  public static string Str(ref byte* p, byte* end) {
    byte* e = Len(ref p, end);
    var s = Encoding.UTF8.GetString(p, (int)(e - p));
    p = e;
    return s;
  }

  /// <summary>
  /// Reads a file at an offset until the buffer is full or the file
  /// ends: one read may return less than it was asked for.
  /// </summary>
  /// <param name="file">The file.</param>
  /// <param name="buffer">Where the bytes go.</param>
  /// <param name="offset">Where in the file to read from.</param>
  /// <returns>The bytes read, less than the buffer where the file ends.
  /// </returns>
  public static int ReadAt(
      SafeFileHandle file, Span<byte> buffer, long offset) {
    int total = 0;
    while (total < buffer.Length) {
      int n = RandomAccess.Read(file, buffer[total..], offset + total);
      if (n == 0)
        break;
      total += n;
    }
    return total;
  }

  /// <summary>Throws for a field that ends after its message.</summary>
  [DoesNotReturn]
  static void TooShort() =>
    throw new InvalidDataException("a field runs past its message");
}
