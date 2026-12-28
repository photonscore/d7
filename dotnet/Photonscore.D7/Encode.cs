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

using System.Runtime.CompilerServices;

namespace Photonscore.D7;

/// <summary>
/// Turns a page of values into its entry, byte for byte what the C++
/// library's <c>SerializeChunk</c> writes.
/// </summary>
/// <remarks>
/// <para>
/// A page is a <c>Data</c> message: the dataset's id, a seed, and one
/// packed field. Integers of 16, 32 and 64 bits are stored as the first
/// value, the seed, and the difference of each value from the one
/// before, as zigzag varints: a column that changes slowly takes one to
/// three bytes a value. Bytes, floats and doubles are stored as they
/// are.
/// </para>
/// <para>
/// A 16-bit difference is taken in <c>int</c> and runs to ±65,535; a
/// 32- or 64-bit one wraps to its width.
/// </para>
/// </remarks>
internal static unsafe class Encode {
  /// <summary>
  /// The room kept before the payload for what is written last, once
  /// the payload's length is known: the entry's and the message's tags
  /// and lengths, the dataset id and the seed.
  /// </summary>
  const int Room = 32;

  /// <summary>
  /// The buffer an entry needs: three bytes for each 16-bit difference
  /// at most, which is more than ten for each 64-bit one, and slack for
  /// the four-byte stores of <see cref="Put32"/> and the 16-byte stores
  /// of <see cref="EncodeU64"/>.
  /// </summary>
  /// <param name="bytesPerPage">A page's size in bytes of values.</param>
  /// <returns>The buffer's size in bytes.</returns>
  public static int Capacity(int bytesPerPage) =>
    Room + bytesPerPage / 2 * 3 + 16;

  /// <summary>Encodes one page.</summary>
  /// <param name="ds">The dataset the page belongs to.</param>
  /// <param name="src">The page's values.</param>
  /// <param name="bytes">Their size in bytes; a last page is short.
  /// </param>
  /// <param name="buf">
  /// A buffer of <see cref="Capacity"/> bytes.
  /// </param>
  /// <returns>
  /// Where the entry lies in <paramref name="buf"/>: its first byte and
  /// its length.
  /// </returns>
  public static (int From, int Len) Page(
      Dataset ds, byte* src, int bytes, byte* buf) {
    // The payload goes in first, after the room; the fields before it
    // are written backwards from there once its length is known
    byte* q = buf + Room;
    long seed = 0;
    int field;
    switch (ds.Type) {
      case SevenType.UInt16: {
          var s = (ushort*)src;
          int n = bytes / 2;
          seed = s[0];
          // The operands promote to int, so the difference does not
          // wrap at 16 bits
          for (int i = 1; i < n; i++)
            q = Put32(q, s[i] - s[i - 1]);
          field = 4;
          break;
        }
      case SevenType.Int16: {
          var s = (short*)src;
          int n = bytes / 2;
          seed = s[0];
          for (int i = 1; i < n; i++)
            q = Put32(q, s[i] - s[i - 1]);
          field = 4;
          break;
        }
      case SevenType.UInt32 or SevenType.Int32: {
          var s = (uint*)src;
          int n = bytes / 4;
          // The seed is sign-extended for a signed type
          seed = ds.Type == SevenType.Int32 ? (int)s[0] : s[0];
          // The difference wraps to 32 bits and is read as signed
          for (int i = 1; i < n; i++)
            q = Put32(q, (int)(s[i] - s[i - 1]));
          field = 4;
          break;
        }
      case SevenType.UInt64 or SevenType.Int64: {
          var s = (ulong*)src;
          int n = bytes / 8;
          seed = (long)s[0];
          q = EncodeU64.Deltas(s, n, q);
          field = 5;
          break;
        }
      default:
        // Bytes, floats and doubles: the values as they are
        new ReadOnlySpan<byte>(src, bytes).CopyTo(new Span<byte>(q, bytes));
        q += bytes;
        field = ds.Type switch {
          SevenType.Single => 6,
          SevenType.Double => 7,
          _ => 8,
        };
        break;
    }
    int payload = (int)(q - (buf + Room));
    ulong zseed = (ulong)((seed << 1) ^ (seed >> 63));
    // proto3 leaves out a field at its default: an id of zero, a seed
    // of zero, an empty packed field. Writing one would change the
    // bytes, so each is counted and written only when it is there.
    int data = (ds.Id != 0 ? 1 + Length(ds.Id) : 0) +
               (zseed != 0 ? 1 + Length(zseed) : 0) +
               (payload > 0 ? 1 + Length((ulong)payload) + payload : 0);
    int prefix = 1 + Length((ulong)data) + data - payload;
    byte* w = buf + Room - prefix;
    // FileEntry's field 2, the Data message, then its length
    *w++ = 0x12;
    w = Put(w, (ulong)data);
    if (ds.Id != 0) {
      *w++ = 0x08;   // field 1, the dataset id
      w = Put(w, ds.Id);
    }
    if (zseed != 0) {
      *w++ = 0x18;   // field 3, the seed
      w = Put(w, zseed);
    }
    if (payload > 0) {
      // The packed field's tag and length end where the payload begins
      *w++ = (byte)(field << 3 | 2);
      Put(w, (ulong)payload);
    }
    return (Room - prefix, prefix + payload);
  }

  /// <summary>
  /// Writes the differences of 64-bit values as zigzag varints, one
  /// after the other: the plain loop.
  /// </summary>
  /// <remarks>
  /// This is the definition of a page of 64-bit values, and what
  /// <see cref="EncodeU64"/> falls back on. It wraps at 64 bits: a
  /// difference is taken modulo 2^64 and read as signed.
  /// </remarks>
  /// <param name="s">The values.</param>
  /// <param name="n">The number of values; one fewer are written.</param>
  /// <param name="q">Where to write.</param>
  /// <returns>The byte after the last varint.</returns>
  public static byte* U64(ulong* s, int n, byte* q) {
    for (int i = 1; i < n; i++) {
      long d = (long)(s[i] - s[i - 1]);
      // Zigzag: the sign goes to the lowest bit
      q = Put(q, (ulong)((d << 1) ^ (d >> 63)));
    }
    return q;
  }

  /// <summary>
  /// Writes a difference of up to 32 bits as a zigzag varint.
  /// </summary>
  /// <remarks>
  /// Nearly every difference fits three bytes, and those are written
  /// without a loop: the three seven-bit groups and their continuation
  /// bits are put into one word and stored as four bytes, of which the
  /// next value overwrites what the varint did not need.
  /// </remarks>
  /// <param name="q">Where to write.</param>
  /// <param name="d">The difference.</param>
  /// <returns>The byte after the varint.</returns>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static byte* Put32(byte* q, int d) {
    uint z = (uint)((d << 1) ^ (d >> 31));
    // Four bytes and more take the plain loop
    if (z >= 1u << 21)
      return Put(q, z);
    // c1 and c2 say whether a second and a third byte follow
    uint c1 = z >= 0x80 ? 1u : 0u, c2 = z >= 0x4000 ? 1u : 0u;
    *(uint*)q = (z & 0x7F) | (c1 << 7) | (((z >> 7) & 0x7F) << 8) |
                (c2 << 15) | ((z >> 14) << 16);
    return q + 1 + c1 + c2;
  }

  /// <summary>
  /// Writes a varint: seven bits a byte, the low ones first, the high
  /// bit set on every byte but the last.
  /// </summary>
  /// <param name="q">Where to write.</param>
  /// <param name="v">The value.</param>
  /// <returns>The byte after the varint.</returns>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static byte* Put(byte* q, ulong v) {
    while (v >= 0x80) {
      *q++ = (byte)(v | 0x80);
      v >>= 7;
    }
    *q++ = (byte)v;
    return q;
  }

  /// <summary>Counts the bytes a value takes as a varint.</summary>
  /// <param name="v">The value.</param>
  /// <returns>One to ten.</returns>
  public static int Length(ulong v) {
    int n = 1;
    while (v >= 0x80) {
      v >>= 7;
      n++;
    }
    return n;
  }
}
