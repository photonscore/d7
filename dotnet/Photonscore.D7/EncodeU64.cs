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
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Photonscore.D7;

/// <summary>
/// Writes the differences of a page of 64-bit values as zigzag varints,
/// four at a step where the processor has AVX2 or NEON.
/// </summary>
/// <remarks>
/// <para>
/// The bytes are those of <see cref="Encode.U64"/>, the plain loop,
/// which stays the definition and the fallback. This class is for time
/// tags: values that grow by a few bytes' worth at a time, millions a
/// second. A plain loop branches on each varint's length, and where the
/// lengths vary, as the gaps of a random stream do, the processor
/// guesses many of them wrong.
/// </para>
/// <para>
/// A step takes four differences. Where all four fit 28 bits, which is
/// four bytes of a varint, they go into four 32-bit lanes. In each lane
/// the bits are spread into bytes of seven, and three compares against
/// the bounds of a one-, two- and three-byte varint give the lane's
/// length and its continuation bits. The four lengths make a key of
/// eight bits. A shuffle looked up by the key packs the lanes' bytes
/// together, one 16-byte store writes them, and a second table says how
/// many of them count. No branch depends on a length.
/// </para>
/// <para>
/// Four differences of which one needs more than 28 bits take the plain
/// loop. For tags in picoseconds that is a gap of over 134 µs.
/// </para>
/// </remarks>
internal static unsafe class EncodeU64 {
  /// <summary>
  /// By the key of four lengths: the 16 shuffle indices that move four
  /// lanes of four bytes into four varints side by side. 256 entries.
  /// </summary>
  static readonly byte* PackShuffles;

  /// <summary>
  /// By the key of four lengths: the bytes the four varints take.
  /// </summary>
  static readonly byte* PackLengths;

  /// <summary>Builds the two tables.</summary>
  static EncodeU64() {
    var shuffles = (byte*)RuntimeHelpers.AllocateTypeAssociatedMemory(
      typeof(EncodeU64), 256 * 16);
    var lengths = (byte*)RuntimeHelpers.AllocateTypeAssociatedMemory(
      typeof(EncodeU64), 256);
    // A key holds each lane's length less one in two bits, the first
    // lane's lowest. An index with its high bit set makes a zero byte.
    new Span<byte>(shuffles, 256 * 16).Fill(0x80);
    for (int key = 0; key < 256; key++) {
      int at = 0;
      for (int lane = 0; lane < 4; lane++) {
        int length = (key >> (2 * lane) & 3) + 1;
        for (int b = 0; b < length; b++)
          shuffles[key * 16 + at++] = (byte)(lane * 4 + b);
      }
      lengths[key] = (byte)at;
    }
    PackShuffles = shuffles;
    PackLengths = lengths;
  }

  /// <summary>
  /// Writes the differences of a page's values by the fastest kernel the
  /// processor has.
  /// </summary>
  /// <param name="s">The page's values.</param>
  /// <param name="n">The number of values; one fewer are written.</param>
  /// <param name="q">
  /// Where to write. The buffer needs 16 bytes beyond the varints: a
  /// step stores 16 bytes whatever it keeps of them.
  /// </param>
  /// <returns>The byte after the last varint.</returns>
  public static byte* Deltas(ulong* s, int n, byte* q) {
    if (Avx2.IsSupported)
      return OnAvx2(s, n, q);
    if (AdvSimd.Arm64.IsSupported)
      return OnNeon(s, n, q);
    return Encode.U64(s, n, q);
  }

  /// <summary>
  /// Writes four differences the plain way: one of them does not fit 28
  /// bits. Kept out of line, since it is rare.
  /// </summary>
  /// <param name="s">The first of the four values; the one before it
  /// is read too.</param>
  /// <param name="q">Where to write.</param>
  /// <returns>The byte after the four varints.</returns>
  [MethodImpl(MethodImplOptions.NoInlining)]
  static byte* FourPlain(ulong* s, byte* q) {
    for (int k = 0; k < 4; k++) {
      long d = (long)(s[k] - s[k - 1]);
      q = Encode.Put(q, (ulong)((d << 1) ^ (d >> 63)));
    }
    return q;
  }

  /// <summary>The kernel for AVX2.</summary>
  /// <remarks>
  /// Not to be inlined: a kernel inlined into a larger method was
  /// measured up to 45 % slower, the method having outgrown what the JIT
  /// keeps in registers.
  /// </remarks>
  /// <param name="s">The page's values.</param>
  /// <param name="n">The number of values.</param>
  /// <param name="q">Where to write, with 16 bytes to spare.</param>
  /// <returns>The byte after the last varint.</returns>
  [MethodImpl(MethodImplOptions.NoInlining)]
  internal static byte* OnAvx2(ulong* s, int n, byte* q) {
    byte* shuffles = PackShuffles, lengths = PackLengths;
    var zero = Vector256<long>.Zero;
    var over28 = Vector256.Create(~0x0FFFFFFFL);
    var lowHalves = Vector256.Create(0, 2, 4, 6, 0, 0, 0, 0);
    var firstBytes = Vector128.Create(
      (byte)0, 4, 8, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80,
      0x80, 0x80, 0x80, 0x80);
    int i = 1;
    for (; i + 4 <= n; i += 4) {
      // Four differences: each value less the one before it
      var d = Avx2.Subtract(Avx.LoadVector256((long*)(s + i)),
                            Avx.LoadVector256((long*)(s + i - 1)));
      // Zigzag is (d << 1) ^ (d >> 63). AVX2 has no arithmetic shift of
      // 64 bits; a compare with zero gives the same mask of the sign.
      var z = Avx2.Xor(Avx2.ShiftLeftLogical(d, 1),
                       Avx2.CompareGreaterThan(zero, d));
      if (!Avx.TestZ(z, over28)) {
        q = FourPlain(s + i, q);
        continue;
      }
      // The low halves of the four, as four 32-bit lanes
      var w = Avx2.PermuteVar8x32(z.AsInt32(), lowHalves).GetLower();
      // 28 bits into four bytes of seven: each group moves up by the
      // number of continuation bits below it
      var bytes = Sse2.Or(
        Sse2.Or(
          Sse2.And(w, Vector128.Create(0x7F)),
          Sse2.And(Sse2.ShiftLeftLogical(w, 1), Vector128.Create(0x7F00))),
        Sse2.Or(
          Sse2.And(Sse2.ShiftLeftLogical(w, 2), Vector128.Create(0x7F0000)),
          Sse2.And(Sse2.ShiftLeftLogical(w, 3),
                   Vector128.Create(0x7F000000))));
      // A lane passes one bound for each byte after its first. Each
      // compare is all ones or zero: it sets a continuation bit, and it
      // counts as minus one.
      var two = Sse2.CompareGreaterThan(w, Vector128.Create(0x7F));
      var three = Sse2.CompareGreaterThan(w, Vector128.Create(0x3FFF));
      var four = Sse2.CompareGreaterThan(w, Vector128.Create(0x1FFFFF));
      bytes = Sse2.Or(bytes, Sse2.Or(
        Sse2.And(two, Vector128.Create(0x80)),
        Sse2.Or(Sse2.And(three, Vector128.Create(0x8000)),
                Sse2.And(four, Vector128.Create(0x800000)))));
      var less = Sse2.Subtract(Vector128<int>.Zero,
                               Sse2.Add(two, Sse2.Add(three, four)));
      uint key = Key(Sse2.ConvertToUInt32(
        Ssse3.Shuffle(less.AsByte(), firstBytes).AsUInt32()));
      Sse2.Store(q, Ssse3.Shuffle(
        bytes.AsByte(), Sse2.LoadVector128(shuffles + key * 16)));
      q += lengths[key];
    }
    return Encode.U64(s + i - 1, n - i + 1, q);
  }

  /// <summary>The kernel for NEON on ARM64.</summary>
  /// <remarks>
  /// Not to be inlined, as <see cref="OnAvx2"/> is not.
  /// </remarks>
  /// <param name="s">The page's values.</param>
  /// <param name="n">The number of values.</param>
  /// <param name="q">Where to write, with 16 bytes to spare.</param>
  /// <returns>The byte after the last varint.</returns>
  [MethodImpl(MethodImplOptions.NoInlining)]
  internal static byte* OnNeon(ulong* s, int n, byte* q) {
    byte* shuffles = PackShuffles, lengths = PackLengths;
    var firstBytes = Vector128.Create(
      (byte)0, 4, 8, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80,
      0x80, 0x80, 0x80, 0x80);
    int i = 1;
    for (; i + 4 <= n; i += 4) {
      // Four differences, two to a vector, and their zigzag
      var d0 = AdvSimd.Subtract(AdvSimd.LoadVector128((long*)(s + i)),
                                AdvSimd.LoadVector128((long*)(s + i - 1)));
      var d1 = AdvSimd.Subtract(AdvSimd.LoadVector128((long*)(s + i + 2)),
                                AdvSimd.LoadVector128((long*)(s + i + 1)));
      var z0 = AdvSimd.Xor(AdvSimd.ShiftLeftLogical(d0, 1),
                           AdvSimd.ShiftRightArithmetic(d0, 63)).AsUInt64();
      var z1 = AdvSimd.Xor(AdvSimd.ShiftLeftLogical(d1, 1),
                           AdvSimd.ShiftRightArithmetic(d1, 63)).AsUInt64();
      // What is left above 28 bits, narrowed with saturation so that no
      // high bit is lost on the way to one 64-bit test
      var over28 = AdvSimd.ShiftRightLogicalNarrowingSaturateLower(
        AdvSimd.Or(z0, z1), 28);
      if (over28.AsUInt64().ToScalar() != 0) {
        q = FourPlain(s + i, q);
        continue;
      }
      var w = AdvSimd.ExtractNarrowingUpper(
        AdvSimd.ExtractNarrowingLower(z0), z1);
      // From here on as OnAvx2 does
      var bytes = AdvSimd.Or(
        AdvSimd.Or(
          AdvSimd.And(w, Vector128.Create(0x7Fu)),
          AdvSimd.And(AdvSimd.ShiftLeftLogical(w, 1),
                      Vector128.Create(0x7F00u))),
        AdvSimd.Or(
          AdvSimd.And(AdvSimd.ShiftLeftLogical(w, 2),
                      Vector128.Create(0x7F0000u)),
          AdvSimd.And(AdvSimd.ShiftLeftLogical(w, 3),
                      Vector128.Create(0x7F000000u))));
      var two = AdvSimd.CompareGreaterThan(w, Vector128.Create(0x7Fu));
      var three = AdvSimd.CompareGreaterThan(w, Vector128.Create(0x3FFFu));
      var four = AdvSimd.CompareGreaterThan(w, Vector128.Create(0x1FFFFFu));
      bytes = AdvSimd.Or(bytes, AdvSimd.Or(
        AdvSimd.And(two, Vector128.Create(0x80u)),
        AdvSimd.Or(AdvSimd.And(three, Vector128.Create(0x8000u)),
                   AdvSimd.And(four, Vector128.Create(0x800000u)))));
      var less = AdvSimd.Negate(
        AdvSimd.Add(two, AdvSimd.Add(three, four)).AsInt32());
      uint key = Key(
        AdvSimd.Arm64.VectorTableLookup(less.AsByte(), firstBytes)
          .AsUInt32().ToScalar());
      AdvSimd.Store(q, AdvSimd.Arm64.VectorTableLookup(
        bytes.AsByte(), AdvSimd.LoadVector128(shuffles + key * 16)));
      q += lengths[key];
    }
    return Encode.U64(s + i - 1, n - i + 1, q);
  }

  /// <summary>
  /// Packs four lengths less one, a byte each, into the key: two bits
  /// each.
  /// </summary>
  /// <remarks>
  /// One multiply does it. The factor has a bit for each move, 24, 18,
  /// 12 and 6 places up, which brings the four values side by side into
  /// the top byte; the products that land below it add up to less than
  /// a carry.
  /// </remarks>
  /// <param name="lengths">
  /// The four values, each 0 to 3, in the four bytes.
  /// </param>
  /// <returns>The key, 0 to 255.</returns>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static uint Key(uint lengths) => lengths * 0x01041040u >> 24;
}
