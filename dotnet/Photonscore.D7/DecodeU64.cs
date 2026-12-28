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
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Photonscore.D7;

/// <summary>
/// Reads a page of 64-bit values from the zigzag varints of their
/// differences, four at a step where the processor has AVX2 or NEON.
/// </summary>
/// <remarks>
/// <para>
/// The values are those of <see cref="Decode.U64"/>, the plain loop,
/// which stays the definition and the fallback. This class is for time
/// tags, whose differences take two to four bytes each.
/// </para>
/// <para>
/// A step loads 16 bytes and takes their stop bits: a byte below 0x80
/// ends a varint. The 16 bits index a table that gives, for the first
/// four varints, how many bytes they take together and a key of their
/// four lengths. A shuffle looked up by the key puts each varint into a
/// 32-bit lane; there its bytes of seven bits are joined, the zigzag is
/// undone, the four differences are widened to 64 bits and added up
/// onto the value before them. Where one of the four is longer than
/// four bytes, the table says zero and one varint is read the plain
/// way.
/// </para>
/// <para>
/// What limits such a loop is not the work of a step but the wait from
/// one step's load to the address of the next: no step can start before
/// the one before it knows its lengths. So a page is cut into parts at
/// bytes where a varint begins, and the parts are decoded in one loop,
/// side by side. A part's place in the output is known before it is
/// decoded: it holds as many values as it has stop bytes. Each part
/// adds up from zero, and a last pass lifts it by the value that ends
/// the part before.
/// </para>
/// </remarks>
internal static unsafe class DecodeU64 {
  /// <summary>
  /// By 16 stop bits: in the high byte the bytes the first four varints
  /// take, in the low byte the key of their lengths, each less one in
  /// two bits. Zero where one of the four is longer than four bytes or
  /// does not end in the 16. 65,536 entries, 128 KB.
  /// </summary>
  static readonly ushort* Keys;

  /// <summary>
  /// By the key of four lengths: the 16 shuffle indices that move each
  /// varint's bytes into a lane of four. 256 entries.
  /// </summary>
  static readonly byte* Shuffles;

  /// <summary>Builds the two tables.</summary>
  static DecodeU64() {
    var keys = (ushort*)RuntimeHelpers.AllocateTypeAssociatedMemory(
      typeof(DecodeU64), 65536 * 2);
    for (int stops = 0; stops < 65536; stops++) {
      int at = 0, key = 0;
      bool fits = true;
      for (int lane = 0; lane < 4 && fits; lane++) {
        // The varint's length: up to and with its stop byte
        int length = 1;
        while (at + length <= 16 && (stops >> (at + length - 1) & 1) == 0)
          length++;
        fits = length <= 4 && at + length <= 16;
        key |= (length - 1) << (2 * lane);
        at += length;
      }
      keys[stops] = fits ? (ushort)(at << 8 | key) : (ushort)0;
    }
    var shuffles = (byte*)RuntimeHelpers.AllocateTypeAssociatedMemory(
      typeof(DecodeU64), 256 * 16);
    for (int key = 0; key < 256; key++) {
      int at = 0;
      for (int lane = 0; lane < 4; lane++) {
        int length = (key >> (2 * lane) & 3) + 1;
        // An index with its high bit set makes a zero byte
        for (int b = 0; b < 4; b++) {
          shuffles[key * 16 + lane * 4 + b] =
            b < length ? (byte)(at + b) : (byte)0x80;
        }
        at += length;
      }
    }
    Keys = keys;
    Shuffles = shuffles;
  }

  /// <summary>
  /// Decodes a page by the fastest kernel the processor has.
  /// </summary>
  /// <param name="p">The differences, null for a page of one value.
  /// </param>
  /// <param name="end">The byte after them.</param>
  /// <param name="seed">The page's first value.</param>
  /// <param name="dst">Where the values go.</param>
  /// <param name="capacity">The values there is room for, at least one.
  /// </param>
  /// <returns>The values decoded.</returns>
  /// <exception cref="InvalidDataException">
  /// The page holds too many values, or a varint is malformed.
  /// </exception>
  public static int Values(
      byte* p, byte* end, long seed, ulong* dst, int capacity) {
    if (p != null) {
      if (Avx2.IsSupported)
        return OnAvx2(p, end, seed, dst, capacity);
      if (AdvSimd.Arm64.IsSupported)
        return OnNeon(p, end, seed, dst, capacity);
    }
    return Decode.U64(p, end, seed, dst, capacity);
  }

  /// <summary>
  /// Finds where a part of a page begins: the first byte at or after a
  /// place that follows a stop byte.
  /// </summary>
  /// <param name="at">The place aimed at, after the page's first byte.
  /// </param>
  /// <param name="end">The byte after the page.</param>
  /// <returns>A byte where a varint begins, or the page's end.</returns>
  static byte* Cut(byte* at, byte* end) {
    while (at < end && (at[-1] & 0x80) != 0)
      at++;
    return at;
  }

  /// <summary>
  /// Reads what a chain's steps left, one varint at a time and checked.
  /// </summary>
  /// <param name="p">Where to read on.</param>
  /// <param name="end">The byte after the chain's bytes.</param>
  /// <param name="cur">The value before the next.</param>
  /// <param name="d">Where the next value goes.</param>
  /// <param name="dend">The end of the room the chain has.</param>
  /// <returns>The place after the last value written.</returns>
  /// <exception cref="InvalidDataException">
  /// The room is full with varints left, or a varint is malformed.
  /// </exception>
  static ulong* Tail(byte* p, byte* end, ulong cur, ulong* d, ulong* dend) {
    while (p < end) {
      if (d == dend)
        TooMany();
      ulong v = Seven.Varint(ref p, end);
      cur += (v >> 1) ^ (0ul - (v & 1));
      *d++ = cur;
    }
    return d;
  }

  /// <summary>
  /// Adds to a part's values the value that ends the part before: the
  /// part was added up from zero.
  /// </summary>
  /// <param name="d">The part's values.</param>
  /// <param name="n">Their number.</param>
  /// <param name="offset">What to add to each.</param>
  static void Lift(ulong* d, int n, ulong offset) {
    int i = 0;
    if (Vector256.IsHardwareAccelerated) {
      var o = Vector256.Create(offset);
      for (; i + 4 <= n; i += 4)
        (Vector256.Load(d + i) + o).Store(d + i);
    } else if (Vector128.IsHardwareAccelerated) {
      var o = Vector128.Create(offset);
      for (; i + 2 <= n; i += 2)
        (Vector128.Load(d + i) + o).Store(d + i);
    }
    for (; i < n; i++)
      d[i] += offset;
  }

  /// <summary>Throws for a page that holds more than a page's values.
  /// </summary>
  [DoesNotReturn]
  static void TooMany() => throw new InvalidDataException(
    "a page holds more values than a page can");

  // ---- AVX2

  /// <summary>The kernel for AVX2: four chains.</summary>
  /// <remarks>
  /// Not to be inlined: a kernel inlined into a larger method was
  /// measured up to 45 % slower, the method having outgrown what the JIT
  /// keeps in registers.
  /// </remarks>
  /// <param name="p">The differences.</param>
  /// <param name="end">The byte after them.</param>
  /// <param name="seed">The page's first value.</param>
  /// <param name="dst">Where the values go.</param>
  /// <param name="capacity">The values there is room for.</param>
  /// <returns>The values decoded.</returns>
  /// <exception cref="InvalidDataException">
  /// The page holds too many values, or a varint is malformed.
  /// </exception>
  [MethodImpl(MethodImplOptions.NoInlining)]
  internal static int OnAvx2(
      byte* p, byte* end, long seed, ulong* dst, int capacity) {
    long bytes = end - p;
    ushort* keys = Keys;
    byte* shuffles = Shuffles;
    *dst = (ulong)seed;
    if (bytes < 256) {
      // Too short to be worth cutting: one chain, and no step at all
      // where there are not the 16 bytes one loads
      ulong* d = dst + 1, dend = dst + capacity;
      var sum = Vector256.Create((ulong)seed);
      for (long left = bytes; left >= 16 && d + 4 <= dend; left = end - p)
        Step256(ref p, end, ref d, ref sum, keys, shuffles);
      return (int)(Tail(p, end, sum.ToScalar(), d, dend) - dst);
    }
    // Four parts, each beginning at a varint's first byte
    byte* b1 = Cut(p + bytes / 4, end), b2 = Cut(p + bytes / 2, end);
    byte* b3 = Cut(p + bytes / 4 * 3, end);
    // A part holds as many values as stop bytes, which places its output
    int c0 = Stops256(p, b1), c1 = Stops256(b1, b2);
    int c2 = Stops256(b2, b3), c3 = Stops256(b3, end);
    if (1L + c0 + c1 + c2 + c3 > capacity)
      TooMany();
    ulong* d0 = dst + 1, d1 = d0 + c0, d2 = d1 + c1, d3 = d2 + c2;
    ulong* e0 = d1, e1 = d2, e2 = d3, e3 = d3 + c3;
    byte* p0 = p, p1 = b1, p2 = b2, p3 = b3;
    // A step loads 16 bytes and writes four values: these are the last
    // places it may start from
    byte* f0 = b1 - 16, f1 = b2 - 16, f2 = b3 - 16, f3 = end - 16;
    var sum0 = Vector256.Create((ulong)seed);
    Vector256<ulong> sum1 = default, sum2 = default, sum3 = default;
    while (p0 <= f0 && p1 <= f1 && p2 <= f2 && p3 <= f3 &&
           d0 + 4 <= e0 && d1 + 4 <= e1 && d2 + 4 <= e2 && d3 + 4 <= e3) {
      Step256(ref p0, b1, ref d0, ref sum0, keys, shuffles);
      Step256(ref p1, b2, ref d1, ref sum1, keys, shuffles);
      Step256(ref p2, b3, ref d2, ref sum2, keys, shuffles);
      Step256(ref p3, end, ref d3, ref sum3, keys, shuffles);
    }
    // The parts need not end together: each goes on alone
    while (p0 <= f0 && d0 + 4 <= e0)
      Step256(ref p0, b1, ref d0, ref sum0, keys, shuffles);
    while (p1 <= f1 && d1 + 4 <= e1)
      Step256(ref p1, b2, ref d1, ref sum1, keys, shuffles);
    while (p2 <= f2 && d2 + 4 <= e2)
      Step256(ref p2, b3, ref d2, ref sum2, keys, shuffles);
    while (p3 <= f3 && d3 + 4 <= e3)
      Step256(ref p3, end, ref d3, ref sum3, keys, shuffles);
    Tail(p0, b1, sum0.ToScalar(), d0, e0);
    Tail(p1, b2, sum1.ToScalar(), d1, e1);
    Tail(p2, b3, sum2.ToScalar(), d2, e2);
    Tail(p3, end, sum3.ToScalar(), d3, e3);
    // In order: each part is lifted by the last value before it, which
    // the lift before has made final
    Lift(e0, c1, e0[-1]);
    Lift(e1, c2, e1[-1]);
    Lift(e2, c3, e2[-1]);
    return 1 + c0 + c1 + c2 + c3;
  }

  /// <summary>One step of a chain on AVX2: four varints, or one read the
  /// plain way.</summary>
  /// <param name="p">Where the chain reads; moved on.</param>
  /// <param name="end">The byte after the chain's bytes.</param>
  /// <param name="d">Where the chain writes; moved on.</param>
  /// <param name="sum">The chain's last value, in every lane.</param>
  /// <param name="keys">The table by stop bits.</param>
  /// <param name="shuffles">The table by key.</param>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static void Step256(ref byte* p, byte* end, ref ulong* d,
                      ref Vector256<ulong> sum, ushort* keys,
                      byte* shuffles) {
    var x = Sse2.LoadVector128(p);
    // MoveMask takes each byte's high bit, the continuation bit: the
    // stop bits are the others
    int k = keys[~Sse2.MoveMask(x) & 0xFFFF];
    if (k == 0) {
      ulong cur = sum.ToScalar();
      ulong v = Seven.Varint(ref p, end);
      cur += (v >> 1) ^ (0ul - (v & 1));
      *d++ = cur;
      sum = Vector256.Create(cur);
      return;
    }
    // Each varint into its lane, low byte first, the rest zero
    var lanes = Ssse3.Shuffle(
      x, Sse2.LoadVector128(shuffles + (k & 0xFF) * 16));
    // Four bytes of seven bits into 28: first each pair of bytes, the
    // second times 128, then the two pairs, the second times 2^14
    var pairs = Ssse3.MultiplyAddAdjacent(
      Vector128.Create((ushort)0x8001).AsByte(),
      Sse2.And(lanes, Vector128.Create((byte)0x7F)).AsSByte());
    var z = Sse2.MultiplyAddAdjacent(
      pairs, Vector128.Create(0x4000_0001).AsInt16());
    // Undo the zigzag: (z >> 1) ^ -(z & 1)
    var delta = Sse2.Xor(
      Sse2.ShiftRightLogical(z, 1),
      Sse2.Subtract(Vector128<int>.Zero, Sse2.And(z, Vector128.Create(1))));
    var q = Avx2.ConvertToVector256Int64(delta).AsUInt64();
    // The running sum of the four: lane i gets lanes 0 to i. First
    // within each half, then the low half's total onto the high half.
    q = Avx2.Add(q, Avx2.ShiftLeftLogical128BitLane(q, 8));
    var low = Avx2.Permute4x64(q, 0x50);
    q = Avx2.Add(q, Avx2.Blend(
      Vector256<ulong>.Zero.AsUInt32(), low.AsUInt32(), 0xF0).AsUInt64());
    q = Avx2.Add(q, sum);
    Avx.Store(d, q);
    sum = Avx2.Permute4x64(q, 0xFF);
    d += 4;
    p += k >> 8;
  }

  /// <summary>Counts the stop bytes in a stretch, on AVX2.</summary>
  /// <param name="p">The first byte.</param>
  /// <param name="end">The byte after the last.</param>
  /// <returns>The bytes below 0x80.</returns>
  static int Stops256(byte* p, byte* end) {
    int n = 0;
    for (; p + 32 <= end; p += 32) {
      n += BitOperations.PopCount(
        ~(uint)Avx2.MoveMask(Avx.LoadVector256(p)));
    }
    for (; p < end; p++)
      n += (*p >> 7) ^ 1;
    return n;
  }

  // ---- NEON

  /// <summary>The kernel for NEON on ARM64: two chains.</summary>
  /// <remarks>
  /// Two, not four: measured on an Apple M1, four chains were no
  /// faster. Not to be inlined, as <see cref="OnAvx2"/> is not.
  /// </remarks>
  /// <param name="p">The differences.</param>
  /// <param name="end">The byte after them.</param>
  /// <param name="seed">The page's first value.</param>
  /// <param name="dst">Where the values go.</param>
  /// <param name="capacity">The values there is room for.</param>
  /// <returns>The values decoded.</returns>
  /// <exception cref="InvalidDataException">
  /// The page holds too many values, or a varint is malformed.
  /// </exception>
  [MethodImpl(MethodImplOptions.NoInlining)]
  internal static int OnNeon(
      byte* p, byte* end, long seed, ulong* dst, int capacity) {
    long bytes = end - p;
    ushort* keys = Keys;
    byte* shuffles = Shuffles;
    *dst = (ulong)seed;
    if (bytes < 128) {
      ulong* d = dst + 1, dend = dst + capacity;
      var sum = Vector128.Create((ulong)seed);
      for (long left = bytes; left >= 16 && d + 4 <= dend; left = end - p)
        Step128(ref p, end, ref d, ref sum, keys, shuffles);
      return (int)(Tail(p, end, sum.ToScalar(), d, dend) - dst);
    }
    byte* mid = Cut(p + bytes / 2, end);
    int c0 = Stops128(p, mid), c1 = Stops128(mid, end);
    if (1L + c0 + c1 > capacity)
      TooMany();
    ulong* d0 = dst + 1, d1 = d0 + c0;
    ulong* e0 = d1, e1 = d1 + c1;
    byte* p0 = p, p1 = mid;
    byte* f0 = mid - 16, f1 = end - 16;
    var sum0 = Vector128.Create((ulong)seed);
    var sum1 = Vector128<ulong>.Zero;
    while (p0 <= f0 && p1 <= f1 && d0 + 4 <= e0 && d1 + 4 <= e1) {
      Step128(ref p0, mid, ref d0, ref sum0, keys, shuffles);
      Step128(ref p1, end, ref d1, ref sum1, keys, shuffles);
    }
    while (p0 <= f0 && d0 + 4 <= e0)
      Step128(ref p0, mid, ref d0, ref sum0, keys, shuffles);
    while (p1 <= f1 && d1 + 4 <= e1)
      Step128(ref p1, end, ref d1, ref sum1, keys, shuffles);
    Tail(p0, mid, sum0.ToScalar(), d0, e0);
    Tail(p1, end, sum1.ToScalar(), d1, e1);
    Lift(e0, c1, e0[-1]);
    return 1 + c0 + c1;
  }

  /// <summary>
  /// Takes the stop bits of 16 bytes with no vector instruction.
  /// </summary>
  /// <remarks>
  /// NEON has nothing like MoveMask, and what stands in for it costs
  /// more than the decoding. A multiply does better: it gathers the
  /// eight high bits of a 64-bit word into its top byte, each landing on
  /// a place of its own, so no two add.
  /// </remarks>
  /// <param name="p">The 16 bytes.</param>
  /// <returns>A bit for each byte below 0x80, the first byte's lowest.
  /// </returns>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static int StopBits(byte* p) {
    const ulong High = 0x8080808080808080, Gather = 0x0002040810204081;
    ulong lo = ~*(ulong*)p & High, hi = ~*(ulong*)(p + 8) & High;
    return (int)(lo * Gather >> 56) | (int)(hi * Gather >> 56) << 8;
  }

  /// <summary>One step of a chain on NEON: four varints, or one read
  /// the plain way.</summary>
  /// <param name="p">Where the chain reads; moved on.</param>
  /// <param name="end">The byte after the chain's bytes.</param>
  /// <param name="d">Where the chain writes; moved on.</param>
  /// <param name="sum">The chain's last value, in both lanes.</param>
  /// <param name="keys">The table by stop bits.</param>
  /// <param name="shuffles">The table by key.</param>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static void Step128(ref byte* p, byte* end, ref ulong* d,
                      ref Vector128<ulong> sum, ushort* keys,
                      byte* shuffles) {
    int k = keys[StopBits(p)];
    if (k == 0) {
      ulong cur = sum.ToScalar();
      ulong v = Seven.Varint(ref p, end);
      cur += (v >> 1) ^ (0ul - (v & 1));
      *d++ = cur;
      sum = Vector128.Create(cur);
      return;
    }
    // Each varint into its lane; an index past 15 makes a zero byte
    var lanes = AdvSimd.Arm64.VectorTableLookup(
      AdvSimd.LoadVector128(p),
      AdvSimd.LoadVector128(shuffles + (k & 0xFF) * 16)).AsUInt32();
    // Four bytes of seven bits into 28: the odd bytes down by one bit,
    // then the high half down by two
    var z = AdvSimd.Or(
      AdvSimd.And(lanes, Vector128.Create(0x007F007Fu)),
      AdvSimd.ShiftRightLogical(
        AdvSimd.And(lanes, Vector128.Create(0x7F007F00u)), 1));
    z = AdvSimd.Or(
      AdvSimd.And(z, Vector128.Create(0x00003FFFu)),
      AdvSimd.ShiftRightLogical(
        AdvSimd.And(z, Vector128.Create(0x3FFF0000u)), 2));
    // Undo the zigzag: (z >> 1) ^ -(z & 1)
    var delta = AdvSimd.Xor(
      AdvSimd.ShiftRightLogical(z, 1),
      AdvSimd.Negate(AdvSimd.And(z, Vector128.Create(1u)).AsInt32())
        .AsUInt32()).AsInt32();
    var a = AdvSimd.SignExtendWideningLower(delta.GetLower()).AsUInt64();
    var b = AdvSimd.SignExtendWideningUpper(delta).AsUInt64();
    // The running sum of the four, two lanes to a vector: within each
    // vector, then the chain's last value, then a's total onto b
    a = AdvSimd.Add(a, AdvSimd.ExtractVector128(Vector128<ulong>.Zero, a, 1));
    b = AdvSimd.Add(b, AdvSimd.ExtractVector128(Vector128<ulong>.Zero, b, 1));
    a = AdvSimd.Add(a, sum);
    b = AdvSimd.Add(b, AdvSimd.Arm64.DuplicateSelectedScalarToVector128(a, 1));
    AdvSimd.Store(d, a);
    AdvSimd.Store(d + 2, b);
    sum = AdvSimd.Arm64.DuplicateSelectedScalarToVector128(b, 1);
    d += 4;
    p += k >> 8;
  }

  /// <summary>Counts the stop bytes in a stretch, on NEON.</summary>
  /// <param name="p">The first byte.</param>
  /// <param name="end">The byte after the last.</param>
  /// <returns>The bytes below 0x80.</returns>
  static int Stops128(byte* p, byte* end) {
    int n = 0;
    for (; p + 16 <= end; p += 16) {
      // Each byte's high bit, inverted and moved to the lowest: a one
      // for a stop byte, and the sixteen are added across
      var stops = AdvSimd.ShiftRightLogical(
        AdvSimd.Not(AdvSimd.LoadVector128(p)), 7);
      n += AdvSimd.Arm64.AddAcross(stops).ToScalar();
    }
    for (; p < end; p++)
      n += (*p >> 7) ^ 1;
    return n;
  }
}
