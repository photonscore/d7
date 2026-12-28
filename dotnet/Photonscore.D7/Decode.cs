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

using System.Diagnostics.CodeAnalysis;

namespace Photonscore.D7;

/// <summary>
/// A page's <c>Data</c> message taken apart: its id, its seed, and where
/// each packed field lies. Nothing is copied; the pointers go into the
/// entry.
/// </summary>
internal unsafe struct DataView {
  /// <summary>The id of the dataset the page belongs to.</summary>
  public uint Id;

  /// <summary>The page's first value, for the integer types.</summary>
  public long Seed;

  /// <summary>
  /// The start and the end of each packed field, null where the page
  /// has none: <c>integers</c>, <c>longs</c> and <c>floats</c>.
  /// </summary>
  public byte* Ints, IntsEnd, Longs, LongsEnd, Floats, FloatsEnd;

  /// <summary>
  /// The start and the end of <c>doubles</c> and of <c>raw_bytes</c>,
  /// null where the page has none.
  /// </summary>
  public byte* Doubles, DoublesEnd, Raw, RawEnd;

  /// <summary>Takes apart an entry that holds a page.</summary>
  /// <param name="p">The entry's first byte.</param>
  /// <param name="len">The entry's length.</param>
  /// <returns>The page's fields.</returns>
  /// <exception cref="InvalidDataException">
  /// The entry holds no page, or the page is not well-formed.
  /// </exception>
  public static DataView Parse(byte* p, int len) {
    byte* end = p + len;
    // A page's entry opens with 0x12: FileEntry's field 2, a message
    if (len < 2 || *p != 0x12) {
      throw new InvalidDataException("a page entry holds no data");
    }
    p++;
    byte* mend = Seven.Len(ref p, end);
    return Message(p, mend);
  }

  /// <summary>Takes apart a <c>Data</c> message.</summary>
  /// <param name="p">The message's first byte.</param>
  /// <param name="mend">The byte after the message.</param>
  /// <returns>The page's fields.</returns>
  /// <exception cref="InvalidDataException">
  /// The message is not well-formed: a field of a wrong wire type, a
  /// packed field given twice, or one that runs past the message.
  /// </exception>
  public static DataView Message(byte* p, byte* mend) {
    DataView d = default;
    while (p < mend) {
      // Each case is a field's number and wire type as one tag byte
      ulong tag = Seven.Varint(ref p, mend);
      switch (tag) {
        case 0x08:   // 1, dataset_id
          d.Id = (uint)Seven.Varint(ref p, mend);
          break;
        case 0x18:   // 3, seed
          d.Seed = Seven.ZigZag(Seven.Varint(ref p, mend));
          break;
        case 0x22:   // 4, integers
          Packed(ref p, mend, ref d.Ints, ref d.IntsEnd);
          break;
        case 0x2A:   // 5, longs
          Packed(ref p, mend, ref d.Longs, ref d.LongsEnd);
          break;
        case 0x32:   // 6, floats
          Packed(ref p, mend, ref d.Floats, ref d.FloatsEnd);
          break;
        case 0x3A:   // 7, doubles
          Packed(ref p, mend, ref d.Doubles, ref d.DoublesEnd);
          break;
        case 0x42:   // 8, raw_bytes
          d.RawEnd = Seven.Len(ref p, mend);
          d.Raw = p;
          p = d.RawEnd;
          break;
        default:
          // A known field in another wire type would be read wrongly;
          // an unknown field is passed, as protobuf passes it
          if (tag >> 3 is 1 or (>= 3 and <= 8)) {
            throw new InvalidDataException(
              $"data field {tag >> 3} in wire type {tag & 7}");
          }
          Seven.Skip(ref p, mend, tag);
          break;
      }
    }
    return d;
  }

  /// <summary>Notes where a packed field lies and passes it.</summary>
  /// <remarks>
  /// Protobuf would join a packed field that is given twice. No writer
  /// of this format does that, so here it is an error.
  /// </remarks>
  /// <param name="p">Where the field's length begins; moved past the
  /// field.</param>
  /// <param name="end">The end of the message.</param>
  /// <param name="start">Gets the field's first byte.</param>
  /// <param name="stop">Gets the byte after the field.</param>
  static void Packed(
      ref byte* p, byte* end, ref byte* start, ref byte* stop) {
    if (start != null) {
      throw new InvalidDataException("a packed data field given twice");
    }
    stop = Seven.Len(ref p, end);
    start = p;
    p = stop;
  }
}

/// <summary>
/// Turns a page's entry back into values, straight into the caller's
/// memory.
/// </summary>
/// <remarks>
/// Integers of 16, 32 and 64 bits are a seed and the zigzag varints of
/// the differences: each value is the one before plus a difference, cut
/// to the type. Floats and doubles are stored as they are. Bytes are
/// stored as they are since the format's patch 2, and as a seed and
/// differences before it.
/// </remarks>
internal static unsafe class Decode {
  /// <summary>Decodes one page.</summary>
  /// <param name="ds">The dataset the page is read for.</param>
  /// <param name="entry">The page's entry.</param>
  /// <param name="len">The entry's length.</param>
  /// <param name="dst">Where the values go.</param>
  /// <param name="capacity">
  /// The values <paramref name="dst"/> has room for: a full page's.
  /// </param>
  /// <returns>The values the page held.</returns>
  /// <exception cref="InvalidDataException">
  /// The page is another dataset's, is not well-formed, or holds more
  /// values than a page can.
  /// </exception>
  public static int Page(
      Dataset ds, byte* entry, int len, byte* dst, int capacity) {
    var d = DataView.Parse(entry, len);
    if (d.Id != ds.Id) {
      throw new InvalidDataException(
        $"a page of dataset {d.Id} listed for {ds.Name}");
    }
    return ds.Type switch {
      SevenType.Int16 or SevenType.UInt16 =>
        U16(d.Ints, d.IntsEnd, d.Seed, (ushort*)dst, capacity),
      SevenType.Int32 or SevenType.UInt32 =>
        U32(d.Ints, d.IntsEnd, d.Seed, (uint*)dst, capacity),
      SevenType.Int64 or SevenType.UInt64 =>
        DecodeU64.Values(d.Longs, d.LongsEnd, d.Seed, (ulong*)dst, capacity),
      // Raw bytes where the page has them; an older file's seed and
      // differences where it does not
      SevenType.Int8 or SevenType.UInt8 => d.RawEnd > d.Raw
        ? Copy(d.Raw, d.RawEnd, 1, dst, capacity)
        : U8(d.Ints, d.IntsEnd, d.Seed, dst, capacity),
      SevenType.Single => Copy(d.Floats, d.FloatsEnd, 4, dst, capacity),
      _ => Copy(d.Doubles, d.DoublesEnd, 8, dst, capacity),
    };
  }

  /// <summary>Copies values that are stored as they are.</summary>
  /// <param name="p">The field's first byte, null for an empty page.
  /// </param>
  /// <param name="end">The byte after the field.</param>
  /// <param name="size">The bytes of one value.</param>
  /// <param name="dst">Where the values go.</param>
  /// <param name="capacity">The values there is room for.</param>
  /// <returns>The values copied.</returns>
  /// <exception cref="InvalidDataException">
  /// The field is no whole number of values, or holds too many.
  /// </exception>
  static int Copy(byte* p, byte* end, int size, byte* dst, int capacity) {
    long bytes = end - p;
    if (bytes % size != 0) {
      throw new InvalidDataException($"{bytes} bytes of {size}-byte values");
    }
    if (bytes / size > capacity)
      TooMany();
    new ReadOnlySpan<byte>(p, (int)bytes)
      .CopyTo(new Span<byte>(dst, (int)bytes));
    return (int)(bytes / size);
  }

  /// <summary>Decodes a page of 16-bit values.</summary>
  /// <remarks>
  /// This is the loop most photons go through. Until ten bytes before
  /// the field's end, the longest a varint gets, it reads bytes without
  /// checking for the end; the last few varints take the checked
  /// reader.
  /// </remarks>
  /// <param name="p">The differences, null for a page of one value.
  /// </param>
  /// <param name="end">The byte after them.</param>
  /// <param name="seed">The page's first value.</param>
  /// <param name="dst">Where the values go.</param>
  /// <param name="capacity">The values there is room for.</param>
  /// <returns>The values decoded.</returns>
  /// <exception cref="InvalidDataException">
  /// The page holds too many values, or a varint is malformed.
  /// </exception>
  public static int U16(
      byte* p, byte* end, long seed, ushort* dst, int capacity) {
    ushort* d = dst, dend = dst + capacity;
    uint cur = (uint)seed;
    *d++ = (ushort)cur;
    if (p == null)
      return 1;
    byte* fast = end - 10;
    while (p < fast) {
      if (d == dend)
        TooMany();
      // The varint, unrolled: one byte is the common case, and each
      // further byte is read only when the one before says so
      uint v = *p++;
      if (v >= 0x80) {
        uint b = *p++;
        v = (v & 0x7F) | (b << 7);
        if (b >= 0x80) {
          b = *p++;
          v = (v & 0x3FFF) | (b << 14);
          if (b >= 0x80) {
            b = *p++;
            v = (v & 0x1FFFFF) | (b << 21);
            if (b >= 0x80) {
              b = *p++;
              v = (v & 0xFFFFFFF) | (b << 28);
              if (b >= 0x80)
                p = High(p);
            }
          }
        }
      }
      // Undo the zigzag, add to the value before, cut to 16 bits
      cur += (v >> 1) ^ (0u - (v & 1));
      *d++ = (ushort)cur;
    }
    while (p < end) {
      if (d == dend)
        TooMany();
      uint v = (uint)Seven.Varint(ref p, end);
      cur += (v >> 1) ^ (0u - (v & 1));
      *d++ = (ushort)cur;
    }
    return (int)(d - dst);
  }

  /// <summary>Decodes a page of 32-bit values.</summary>
  /// <param name="p">The differences, null for a page of one value.
  /// </param>
  /// <param name="end">The byte after them.</param>
  /// <param name="seed">The page's first value.</param>
  /// <param name="dst">Where the values go.</param>
  /// <param name="capacity">The values there is room for.</param>
  /// <returns>The values decoded.</returns>
  /// <exception cref="InvalidDataException">
  /// The page holds too many values, or a varint is malformed.
  /// </exception>
  public static int U32(
      byte* p, byte* end, long seed, uint* dst, int capacity) {
    uint* d = dst, dend = dst + capacity;
    uint cur = (uint)seed;
    *d++ = cur;
    if (p == null)
      return 1;
    while (p < end) {
      if (d == dend)
        TooMany();
      uint v = (uint)Seven.Varint(ref p, end);
      cur += (v >> 1) ^ (0u - (v & 1));
      *d++ = cur;
    }
    return (int)(d - dst);
  }

  /// <summary>
  /// Decodes a page of bytes that an older file stored as a seed and
  /// differences.
  /// </summary>
  /// <param name="p">The differences, null for a page of one value.
  /// </param>
  /// <param name="end">The byte after them.</param>
  /// <param name="seed">The page's first value.</param>
  /// <param name="dst">Where the values go.</param>
  /// <param name="capacity">The values there is room for.</param>
  /// <returns>The values decoded.</returns>
  /// <exception cref="InvalidDataException">
  /// The page holds too many values, or a varint is malformed.
  /// </exception>
  public static int U8(
      byte* p, byte* end, long seed, byte* dst, int capacity) {
    byte* d = dst, dend = dst + capacity;
    uint cur = (uint)seed;
    *d++ = (byte)cur;
    if (p == null)
      return 1;
    while (p < end) {
      if (d == dend)
        TooMany();
      uint v = (uint)Seven.Varint(ref p, end);
      cur += (v >> 1) ^ (0u - (v & 1));
      *d++ = (byte)cur;
    }
    return (int)(d - dst);
  }

  /// <summary>
  /// Decodes a page of 64-bit values, one varint after the other: the
  /// plain loop.
  /// </summary>
  /// <remarks>
  /// This is the definition, and what <see cref="DecodeU64"/> falls
  /// back on. As <see cref="U16"/>, the loop runs unchecked until ten
  /// bytes before the field's end and checked after.
  /// </remarks>
  /// <param name="p">The differences, null for a page of one value.
  /// </param>
  /// <param name="end">The byte after them.</param>
  /// <param name="seed">The page's first value.</param>
  /// <param name="dst">Where the values go.</param>
  /// <param name="capacity">The values there is room for.</param>
  /// <returns>The values decoded.</returns>
  /// <exception cref="InvalidDataException">
  /// The page holds too many values, or a varint is malformed.
  /// </exception>
  public static int U64(
      byte* p, byte* end, long seed, ulong* dst, int capacity) {
    ulong* d = dst, dend = dst + capacity;
    ulong cur = (ulong)seed;
    *d++ = cur;
    if (p == null)
      return 1;
    byte* fast = end - 10;
    while (p < fast) {
      if (d == dend)
        TooMany();
      // One byte without a loop; more, seven bits at a time
      ulong v = *p++;
      if (v >= 0x80) {
        v &= 0x7F;
        int shift = 7;
        ulong b;
        do {
          if (shift > 63)
            TooLong();
          b = *p++;
          v |= (b & 0x7F) << shift;
          shift += 7;
        } while (b >= 0x80);
      }
      cur += (v >> 1) ^ (0ul - (v & 1));
      *d++ = cur;
    }
    while (p < end) {
      if (d == dend)
        TooMany();
      ulong v = Seven.Varint(ref p, end);
      cur += (v >> 1) ^ (0ul - (v & 1));
      *d++ = cur;
    }
    return (int)(d - dst);
  }

  /// <summary>
  /// Passes bytes six to ten of a varint read as 32 bits: they carry
  /// nothing the value keeps, as protobuf's <c>ReadVarint32</c> has it.
  /// </summary>
  /// <param name="p">The varint's sixth byte.</param>
  /// <returns>The byte after the varint.</returns>
  static byte* High(byte* p) {
    for (int i = 0; i < 5; i++) {
      if (*p++ < 0x80)
        return p;
    }
    TooLong();
    return p;
  }

  /// <summary>Throws for a page that holds more than a page's values.
  /// </summary>
  [DoesNotReturn]
  static void TooMany() => throw new InvalidDataException(
    "a page holds more values than a page can");

  /// <summary>Throws for a varint that does not end in ten bytes.
  /// </summary>
  [DoesNotReturn]
  static void TooLong() =>
    throw new InvalidDataException("a varint longer than ten bytes");
}
