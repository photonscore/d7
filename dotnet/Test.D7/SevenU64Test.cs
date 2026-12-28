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

using Photonscore.D7;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using Xunit;

namespace Test.D7;

// The u64 kernels against a model written from the format's definition,
// which shares no code with them: every kernel this machine has, the plain
// loop among them (README.md, *Decisions in force*)
public unsafe class SevenU64Test {
  delegate byte* Encoder(ulong* s, int n, byte* q);

  delegate int Decoder(
    byte* p, byte* end, long seed, ulong* dst, int capacity);

  static List<(string Name, Encoder Encode)> Encoders() {
    var all = new List<(string, Encoder)> {
      ("plain", Encode.U64), ("chosen", EncodeU64.Deltas),
    };
    if (Avx2.IsSupported)
      all.Add(("avx2", EncodeU64.OnAvx2));
    if (AdvSimd.Arm64.IsSupported)
      all.Add(("neon", EncodeU64.OnNeon));
    return all;
  }

  static List<(string Name, Decoder Decode)> Decoders() {
    var all = new List<(string, Decoder)> {
      ("plain", Decode.U64), ("chosen", DecodeU64.Values),
    };
    if (Avx2.IsSupported)
      all.Add(("avx2", DecodeU64.OnAvx2));
    if (AdvSimd.Arm64.IsSupported)
      all.Add(("neon", DecodeU64.OnNeon));
    return all;
  }

  // The definition: each value less the one before it, modulo 2^64, as a
  // zigzag varint, seven bits a byte from the lowest
  static byte[] Model(ulong[] values) {
    var bytes = new List<byte>();
    for (int i = 1; i < values.Length; i++) {
      ulong d = unchecked(values[i] - values[i - 1]);
      ulong z = d >> 63 == 1 ? ~(d << 1) : d << 1;
      do {
        byte low = (byte)(z & 0x7F);
        z >>= 7;
        bytes.Add(z != 0 ? (byte)(low | 0x80) : low);
      } while (z != 0);
    }
    return [.. bytes];
  }

  // The definition read back, whatever the varints' lengths
  static ulong[] Model(ulong seed, byte[] bytes) {
    var values = new List<ulong> { seed };
    ulong z = 0;
    int shift = 0;
    foreach (byte b in bytes) {
      z |= (ulong)(b & 0x7F) << shift;
      shift += 7;
      if (b >= 0x80)
        continue;
      ulong d = z % 2 == 1 ? ~(z >> 1) : z >> 1;
      values.Add(unchecked(values[^1] + d));
      z = 0;
      shift = 0;
    }
    return [.. values];
  }

  static byte[] Encoded(Encoder encode, ulong[] values) {
    // Ten bytes a varint at most, the 16 a step may store, then a guard
    const int Guard = 64;
    int room = values.Length * 10 + 16;
    var buffer = new byte[room + Guard];
    buffer.AsSpan(room).Fill(0xA5);
    int length;
    fixed (ulong* s = values)
    fixed (byte* q = buffer) {
      length = (int)(encode(s, values.Length, q) - q);
    }
    Assert.All(buffer[room..], b => Assert.Equal((byte)0xA5, b));
    return buffer[..length];
  }

  static ulong[] Decoded(Decoder decode, ulong seed, byte[] bytes,
                         int capacity) {
    const int Guard = 8;
    var values = new ulong[capacity + Guard];
    values.AsSpan(capacity).Fill(0xA5A5A5A5A5A5A5A5);
    int count;
    fixed (byte* p = bytes)
    fixed (ulong* d = values) {
      // An empty field is no field: the decoders take null for it
      count = decode(bytes.Length == 0 ? null : p, p + bytes.Length,
                     (long)seed, d, capacity);
    }
    Assert.All(values[capacity..],
               v => Assert.Equal(0xA5A5A5A5A5A5A5A5, v));
    return values[..count];
  }

  // A zigzag value that takes exactly `length` bytes as a varint
  static ulong OfLength(Random rng, int length) {
    ulong lo = length == 1 ? 0 : 1ul << (7 * length - 7);
    ulong hi = length == 10 ? ulong.MaxValue : (1ul << (7 * length)) - 1;
    return lo + (ulong)rng.NextInt64() % (hi - lo + 1);
  }

  // Values whose differences take the lengths picked, either sign
  static ulong[] Walk(Random rng, int n, Func<int, int> lengthAt) {
    var values = new ulong[n];
    values[0] = (ulong)rng.NextInt64();
    for (int i = 1; i < n; i++) {
      ulong z = OfLength(rng, lengthAt(i));
      ulong d = z % 2 == 1 ? ~(z >> 1) : z >> 1;
      values[i] = unchecked(values[i - 1] + d);
    }
    return values;
  }

  // Tags in picoseconds: a Poisson stream's gaps are exponential, a
  // periodic signal's tags sit on a grid with 10 ps of jitter
  static ulong[] Tags(Random rng, int n, double megahertz, bool poisson) {
    double period = 1e6 / megahertz;
    var values = new ulong[n];
    ulong at = 1000;
    for (int i = 0; i < n; i++) {
      if (poisson) {
        at += (ulong)Math.Round(-Math.Log(1 - rng.NextDouble()) * period);
        values[i] = at;
      } else {
        values[i] = (ulong)(1000 + Math.Round(
          i * period + 10 * (rng.NextDouble() + rng.NextDouble() - 1)));
      }
    }
    return values;
  }

  // What the kernels must get right: every stream of tags, every length a
  // varint has, the bounds between lengths, a long value at each place in
  // a step of four, and pages from one value to past every cut
  static IEnumerable<(string Name, ulong[] Values)> Pages() {
    var rng = new Random(381);
    foreach (int n in new[] { 1, 2, 3, 4, 5, 6, 8, 9, 100, 2047, 2048 }) {
      foreach (double mhz in new[] { 1.0, 2, 20 })
        yield return ($"poisson {mhz} MHz, {n}", Tags(rng, n, mhz, true));
      foreach (double mhz in new[] { 1.0, 2, 20, 50 })
        yield return ($"periodic {mhz} MHz, {n}", Tags(rng, n, mhz, false));
      yield return ($"lengths 1 to 10, {n}",
                    Walk(rng, n, _ => rng.Next(1, 11)));
      yield return ($"lengths 1 to 4, {n}",
                    Walk(rng, n, _ => rng.Next(1, 5)));
      for (int length = 1; length <= 10; length++) {
        yield return ($"all of length {length}, {n}",
                      Walk(rng, n, _ => length));
      }
    }
    // One value of each longer length at each place in a step, among
    // short ones, and near the page's cuts
    for (int length = 5; length <= 10; length++) {
      for (int place = 0; place < 4; place++) {
        yield return ($"a {length} at {place} of four",
                      Walk(rng, 2048, i => i % 4 == place && i % 52 < 4
                                             ? length : rng.Next(2, 5)));
      }
    }
    // The bounds between lengths, as differences of either sign
    var edges = new List<ulong> { 5 };
    for (int bits = 6; bits <= 63; bits++) {
      foreach (long step in new[] { -1L, 0, 1 }) {
        ulong d = (1ul << bits) + (ulong)step;
        edges.Add(unchecked(edges[^1] + d));
        edges.Add(unchecked(edges[^1] - d));
      }
    }
    edges.Add(unchecked(edges[^1] + (1ul << 63)));
    edges.Add(0);
    edges.Add(ulong.MaxValue);
    edges.Add(0);
    yield return ("the bounds between lengths", [.. edges]);
  }

  [Fact]
  public void EveryEncoderWritesTheModelsBytes() {
    foreach (var (name, values) in Pages()) {
      var want = Model(values);
      foreach (var (kernel, encode) in Encoders()) {
        var got = Encoded(encode, values);
        Assert.True(want.AsSpan().SequenceEqual(got), $"{kernel}: {name}");
      }
    }
  }

  [Fact]
  public void EveryDecoderReadsTheModelsValues() {
    foreach (var (name, values) in Pages()) {
      var bytes = Model(values);
      foreach (var (kernel, decode) in Decoders()) {
        foreach (int room in new[] { values.Length, values.Length + 7 }) {
          var got = Decoded(decode, values[0], bytes, room);
          Assert.True(values.AsSpan().SequenceEqual(got),
                      $"{kernel}: {name}, room for {room}");
        }
      }
    }
  }

  // A varint may be longer than its value needs, with zero groups on top:
  // no writer of the format makes one, and a reader takes it as protobuf
  // does
  [Fact]
  public void PaddedVarintsReadAsTheModelReadsThem() {
    var rng = new Random(7);
    var bytes = new List<byte>();
    for (int i = 0; i < 3000; i++) {
      ulong z = OfLength(rng, rng.Next(1, 5));
      int length = rng.Next(1, 11);
      for (int b = 0; b < length; b++) {
        bool last = b == length - 1;
        // Bits past the length asked for are dropped, as a writer that
        // asked for fewer bytes would have dropped them
        bytes.Add((byte)((z >> (7 * b) & 0x7F) | (last ? 0u : 0x80u)));
      }
    }
    byte[] page = [.. bytes];
    var want = Model(42, page);
    Assert.Equal(3001, want.Length);
    foreach (var (kernel, decode) in Decoders()) {
      var got = Decoded(decode, 42, page, want.Length);
      Assert.True(want.AsSpan().SequenceEqual(got), kernel);
    }
  }

  // Too many values for the room, a varint cut by the page's end, and one
  // of eleven bytes, at the start, in the middle and at the end of a page
  [Fact]
  public void EveryDecoderRefusesADamagedPage() {
    var rng = new Random(11);
    var values = Walk(rng, 2048, _ => rng.Next(2, 5));
    var bytes = Model(values);
    byte[] eleven = [.. Enumerable.Repeat((byte)0xFF, 10), 0x01];
    // A page that ends on a byte with more to follow, short and long
    int inside = 300;
    while (bytes[inside - 1] < 0x80)
      inside++;
    foreach (var (kernel, decode) in Decoders()) {
      Assert.Throws<InvalidDataException>(
        () => Decoded(decode, values[0], bytes, values.Length - 1));
      Assert.Throws<InvalidDataException>(
        () => Decoded(decode, values[0], bytes[..10], 2));
      Assert.Throws<InvalidDataException>(
        () => Decoded(decode, values[0], bytes[..inside], 4096));
      Assert.Throws<InvalidDataException>(
        () => Decoded(decode, values[0], [.. bytes, 0x80], 4096));
      foreach (int at in new[] { 0, bytes.Length / 2, bytes.Length }) {
        // Cut where a varint begins, so that only the eleven are wrong
        int cut = at;
        while (cut > 0 && cut < bytes.Length && bytes[cut - 1] >= 0x80)
          cut++;
        byte[] damaged = [.. bytes[..cut], .. eleven, .. bytes[cut..]];
        var thrown = Record.Exception(
          () => Decoded(decode, values[0], damaged, 4096));
        Assert.True(thrown is InvalidDataException, $"{kernel} at {at}");
      }
    }
  }
}
