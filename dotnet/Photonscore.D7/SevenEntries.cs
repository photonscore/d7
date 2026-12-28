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

using System.Text;

namespace Photonscore.D7;

/// <summary>
/// Builds the entries that are not pages: the header, the indexes and
/// the epilogue.
/// </summary>
/// <remarks>
/// They come out as the C++ library's protobuf writes them, so that a
/// file is the same bytes from either writer: the fields in the order
/// of their numbers, a field at its default left out, and both the key
/// and the value of a map entry written even when empty.
/// </remarks>
internal static unsafe class SevenEntries {
  /// <summary>
  /// The blocks between running indexes that a header announces: 512
  /// blocks are 8 MB.
  /// </summary>
  public const int IndexStep = 512;

  /// <summary>The patch version this writer writes.</summary>
  public const int VersionPatch = 2;

  /// <summary>
  /// The estimated size from which a global index is cut into several
  /// entries: three quarters of the longest entry, 12 MB. The estimate
  /// is 12 bytes a page plus each attribute's key and value.
  /// </summary>
  public const long SplitAt = (16L << 20) * 3 / 4;

  /// <summary>Builds the header entry.</summary>
  /// <param name="toc">The datasets, in the order of their ids.</param>
  /// <returns>The entry.</returns>
  public static byte[] Header(IReadOnlyList<Dataset> toc) {
    var h = new Proto();
    h.String(1, Seven.HeaderSignature);
    h.Varint(2, 1);   // version_major
    h.Varint(4, VersionPatch);
    h.Varint(6, IndexStep);
    foreach (var ds in toc) {
      var d = new Proto();
      d.String(1, ds.Name);
      d.Varint(2, (ulong)ds.Type);
      // The shape, packed: a zero for the items, then an item's own
      // dimensions
      var size = new Proto();
      size.Raw(0);
      for (int i = 1; i < ds.Dims.Length; i++)
        size.Raw((ulong)ds.Dims[i]);
      d.Bytes(3, size.Span);
      h.Bytes(7, d.Span);
    }
    // The header is field 1 of the entry
    var e = new Proto();
    e.Bytes(1, h.Span);
    return e.ToArray();
  }

  /// <summary>Builds the epilogue entry.</summary>
  /// <param name="globalIndexOffset">
  /// Where the global index begins in the file.
  /// </param>
  /// <returns>The entry.</returns>
  public static byte[] Epilogue(long globalIndexOffset) {
    var p = new Proto();
    p.Varint(1, (ulong)globalIndexOffset);
    p.String(2, Seven.EpilogueSignature);
    var e = new Proto();
    e.Bytes(4, p.Span);
    return e.ToArray();
  }

  /// <summary>
  /// Builds the global index: every page and every attribute, as one
  /// entry or, when that would be too long, as several.
  /// </summary>
  /// <remarks>
  /// The cut is the C++ library's <c>SerializeLargeEntry</c>. Below the
  /// bound, one index holds all. From the bound up, the attributes come
  /// first, in indexes of their own, and then the pages, 2^20 to an
  /// index. A reader joins what it finds between the offset the
  /// epilogue names and the epilogue.
  /// </remarks>
  /// <param name="pages">Every page, in file order.</param>
  /// <param name="attributes">
  /// Every attribute as UTF-8, the marker among them.
  /// </param>
  /// <param name="splitAt">The bound; tests lower it.</param>
  /// <returns>The entries, in the order to write them.</returns>
  public static List<byte[]> GlobalIndex(
      List<(uint Id, long Offset)> pages,
      IReadOnlyList<(byte[] Key, byte[] Value)> attributes,
      long splitAt = SplitAt) {
    long estimate = 12L * pages.Count;
    foreach (var (key, value) in attributes) {
      estimate += key.Length + value.Length;
    }
    if (estimate < splitAt)
      return [Index(pages, 0, pages.Count, attributes)];
    var entries = new List<byte[]>();
    // The attributes: a new index is begun when the next attribute
    // would bring the one in hand to the bound
    var chunk = new List<(byte[] Key, byte[] Value)>();
    long size = 0;
    foreach (var kv in attributes) {
      long n = kv.Key.Length + kv.Value.Length;
      if (size + n >= splitAt && chunk.Count > 0) {
        entries.Add(Index(pages, 0, 0, chunk));
        chunk.Clear();
        size = 0;
      }
      chunk.Add(kv);
      size += n;
    }
    if (size > 0)
      entries.Add(Index(pages, 0, 0, chunk));
    // The pages: at 12 bytes each, an index is full at 2^20 of them
    int from = 0;
    size = 0;
    for (int i = 0; i < pages.Count; i++) {
      size += 12;
      if (size < splitAt)
        continue;
      entries.Add(Index(pages, from, i + 1 - from, []));
      from = i + 1;
      size = 0;
    }
    if (size > 0)
      entries.Add(Index(pages, from, pages.Count - from, []));
    return entries;
  }

  /// <summary>
  /// Builds one index entry: a range of pages, then attributes.
  /// </summary>
  /// <remarks>
  /// An index of a million pages is over ten megabytes, so it is
  /// written in two passes into an array of the exact size: the first
  /// adds up the lengths, the second writes.
  /// </remarks>
  /// <param name="pages">The pages the range is taken from.</param>
  /// <param name="from">The first page of the range.</param>
  /// <param name="count">The pages in the range.</param>
  /// <param name="attributes">The attributes, as UTF-8.</param>
  /// <returns>The entry.</returns>
  public static byte[] Index(
      List<(uint Id, long Offset)> pages, int from, int count,
      IReadOnlyList<(byte[] Key, byte[] Value)> attributes) {
    // Each element is a tag, its length and its body
    long body = 0;
    for (int i = from; i < from + count; i++) {
      int info = Info(pages[i].Id, pages[i].Offset);
      body += 1 + Encode.Length((ulong)info) + info;
    }
    foreach (var (key, value) in attributes) {
      int kv = Pair(key, value);
      body += 1 + Encode.Length((ulong)kv) + kv;
    }
    var entry = new byte[1 + Encode.Length((ulong)body) + body];
    fixed (byte* e = entry) {
      byte* q = e;
      *q++ = 0x1A;   // the entry's field 3, the index
      q = Encode.Put(q, (ulong)body);
      for (int i = from; i < from + count; i++) {
        var (id, offset) = pages[i];
        *q++ = 0x0A;   // field 1, a page: its dataset and its offset
        q = Encode.Put(q, (ulong)Info(id, offset));
        // An id of zero and an offset of zero are defaults: left out
        if (id != 0) {
          *q++ = 0x08;
          q = Encode.Put(q, id);
        }
        if (offset != 0) {
          *q++ = 0x10;
          q = Encode.Put(q, (ulong)offset);
        }
      }
      foreach (var (key, value) in attributes) {
        *q++ = 0x12;   // field 2, a map entry: a key and a value
        q = Encode.Put(q, (ulong)Pair(key, value));
        q = Field(q, 0x0A, key);
        q = Field(q, 0x12, value);
      }
    }
    return entry;
  }

  /// <summary>Counts the bytes of a page's element of an index.</summary>
  /// <param name="id">The dataset's id.</param>
  /// <param name="offset">The page's offset.</param>
  /// <returns>The body's length, without its tag and length.</returns>
  static int Info(uint id, long offset) =>
    (id != 0 ? 1 + Encode.Length(id) : 0) +
    (offset != 0 ? 1 + Encode.Length((ulong)offset) : 0);

  /// <summary>Counts the bytes of an attribute's map entry.</summary>
  /// <param name="key">The key, as UTF-8.</param>
  /// <param name="value">The value, as UTF-8.</param>
  /// <returns>The body's length, without its tag and length.</returns>
  static int Pair(byte[] key, byte[] value) =>
    2 + Encode.Length((ulong)key.Length) + key.Length +
    Encode.Length((ulong)value.Length) + value.Length;

  /// <summary>Writes a field of bytes: a tag, a length, the bytes.
  /// </summary>
  /// <param name="q">Where to write.</param>
  /// <param name="tag">The field's tag.</param>
  /// <param name="bytes">The field's bytes.</param>
  /// <returns>The byte after the field.</returns>
  static byte* Field(byte* q, byte tag, byte[] bytes) {
    *q++ = tag;
    q = Encode.Put(q, (ulong)bytes.Length);
    bytes.CopyTo(new Span<byte>(q, bytes.Length));
    return q + bytes.Length;
  }

  /// <summary>
  /// A growing buffer with just enough of protobuf's wire form for the
  /// header and the epilogue, which are small and written once.
  /// </summary>
  sealed class Proto {
    /// <summary>The bytes, of which the first <see cref="_n"/> are
    /// written.</summary>
    byte[] _b = new byte[256];

    /// <summary>The bytes written.</summary>
    int _n;

    /// <summary>What is written so far.</summary>
    public ReadOnlySpan<byte> Span => _b.AsSpan(0, _n);

    /// <summary>Copies what is written.</summary>
    /// <returns>A new array of exactly those bytes.</returns>
    public byte[] ToArray() => _b[.._n];

    /// <summary>Writes a varint with no tag before it.</summary>
    /// <param name="v">The value.</param>
    public void Raw(ulong v) {
      Ensure(10);
      fixed (byte* b = _b)
        _n = (int)(Encode.Put(b + _n, v) - b);
    }

    /// <summary>
    /// Writes a varint field, or nothing when the value is zero: the
    /// default is left out.
    /// </summary>
    /// <param name="field">The field's number.</param>
    /// <param name="v">The value.</param>
    public void Varint(int field, ulong v) {
      if (v == 0)
        return;
      Raw((ulong)(field << 3));
      Raw(v);
    }

    /// <summary>
    /// Writes a string field, or nothing when the string is empty.
    /// </summary>
    /// <param name="field">The field's number.</param>
    /// <param name="s">The string.</param>
    public void String(int field, string s) {
      if (s.Length != 0)
        Bytes(field, Encoding.UTF8.GetBytes(s));
    }

    /// <summary>
    /// Writes a length-delimited field, empty or not: a nested message
    /// or a packed field.
    /// </summary>
    /// <param name="field">The field's number.</param>
    /// <param name="bytes">The field's bytes.</param>
    public void Bytes(int field, ReadOnlySpan<byte> bytes) {
      Raw((ulong)(field << 3 | 2));
      Raw((ulong)bytes.Length);
      Ensure(bytes.Length);
      bytes.CopyTo(_b.AsSpan(_n));
      _n += bytes.Length;
    }

    /// <summary>Makes room for more bytes.</summary>
    /// <param name="more">The bytes about to be written.</param>
    void Ensure(int more) {
      if (_n + more > _b.Length) {
        Array.Resize(ref _b, Math.Max(_b.Length * 2, _n + more));
      }
    }
  }
}
