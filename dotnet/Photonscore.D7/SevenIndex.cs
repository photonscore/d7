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

namespace Photonscore.D7;

/// <summary>
/// What opening a file learns: the table of contents, where every
/// dataset's pages lie and how many values they hold, the attributes,
/// and whether the file had to be recovered.
/// </summary>
/// <remarks>
/// <para>
/// A file that was closed ends in an epilogue, which names the offset
/// of the global index: every page and every attribute. Such a file
/// opens from those two reads.
/// </para>
/// <para>
/// A file that was not closed has no epilogue. While it is written, a
/// running index follows the page that crosses each multiple of 8 MB,
/// listing the pages since the index before. Recovery reads those, and
/// then scans the entries after the last one.
/// </para>
/// </remarks>
internal sealed unsafe class SevenIndex {
  /// <summary>The datasets, by id.</summary>
  public Dataset[] ById = [];

  /// <summary>The attributes found.</summary>
  public readonly Dictionary<string, string> Attributes =
    new(StringComparer.Ordinal);

  /// <summary>A page's size in bytes of values.</summary>
  public int BytesPerPage = Seven.DefaultBytesPerPage;

  /// <summary>
  /// The blocks between running indexes, from the header; zero where it
  /// names none.
  /// </summary>
  public int IndexStep;

  /// <summary>The format's patch version, from the header.</summary>
  public uint VersionPatch;

  /// <summary>
  /// Whether the pages were found by the recovery scan, not through the
  /// global index.
  /// </summary>
  public bool Recovered;

  /// <summary>
  /// Every page's offset, sorted, and after them the offset where the
  /// data ends.
  /// </summary>
  long[] _starts = [];

  /// <summary>Opens a file's index.</summary>
  /// <param name="file">The file.</param>
  /// <param name="length">The file's length.</param>
  /// <returns>The index.</returns>
  /// <exception cref="InvalidDataException">
  /// The file is not a seven file, or is damaged beyond recovery.
  /// </exception>
  public static SevenIndex Open(SafeFileHandle file, long length) {
    var ix = new SevenIndex();
    var cursor = new EntryCursor(file, length);
    ix.ReadHeader(cursor);
    if (!ix.ReadGlobalIndex(cursor)) {
      ix.Recovered = true;
      ix.Recover(cursor);
    }
    ix.Count(cursor);
    return ix;
  }

  /// <summary>
  /// Finds where the next page after a given one begins: a page's entry
  /// ends there at the latest, which bounds the read that fetches it.
  /// </summary>
  /// <param name="offset">A page's offset.</param>
  /// <returns>
  /// The next page's offset, or where the data ends after the last.
  /// </returns>
  public long NextStart(long offset) =>
    _starts[Array.BinarySearch(_starts, offset) + 1];

  /// <summary>Reads the header, the entry at offset zero.</summary>
  /// <param name="cursor">The file's entries.</param>
  /// <exception cref="InvalidDataException">
  /// The file does not begin with a seven header.
  /// </exception>
  void ReadHeader(EntryCursor cursor) {
    if (!cursor.Read(0, out var entry, out _)) {
      throw new InvalidDataException("not a seven file: no header");
    }
    fixed (byte* e = entry) {
      var kind = Seven.Payload(e, entry.Length, out var p, out var end);
      if (kind != Seven.Kind.Header) {
        throw new InvalidDataException("not a seven file: no header");
      }
      ParseHeader(p, end);
    }
  }

  /// <summary>Parses a <c>Header</c> message.</summary>
  /// <param name="p">The message's first byte.</param>
  /// <param name="end">The byte after the message.</param>
  /// <exception cref="InvalidDataException">
  /// The signature is missing, the version is newer than this reader,
  /// or the table of contents does not hold together.
  /// </exception>
  void ParseHeader(byte* p, byte* end) {
    var toc = new List<Dataset>();
    bool signed = false;
    while (p < end) {
      // Each case is a field's number and wire type as one tag byte
      ulong tag = Seven.Varint(ref p, end);
      switch (tag) {
        case 0x0A:   // 1, the signature
          signed = Seven.Str(ref p, end) == Seven.HeaderSignature;
          break;
        case 0x10:   // 2, version_major
          if ((uint)Seven.Varint(ref p, end) > 1) {
            throw new InvalidDataException("seven of a version after 1");
          }
          break;
        case 0x20:   // 4, version_patch
          VersionPatch = (uint)Seven.Varint(ref p, end);
          break;
        case 0x30:   // 6, index_step
          IndexStep = (int)Math.Min((uint)Seven.Varint(ref p, end), 1 << 30);
          break;
        case 0x40:   // 8, bytes_per_page: no writer writes it yet
          uint bytes = (uint)Seven.Varint(ref p, end);
          if (bytes > Seven.MaxEntry) {
            throw new InvalidDataException($"pages of {bytes} bytes");
          }
          if (bytes != 0)
            BytesPerPage = (int)bytes;
          break;
        case 0x3A:   // 7, a dataset of the table of contents
          toc.Add(ParseDataset(ref p, end, (uint)toc.Count));
          break;
        default:
          Seven.Skip(ref p, end, tag);
          break;
      }
    }
    if (!signed)
      throw new InvalidDataException("not a seven file");
    var names = new HashSet<string>(StringComparer.Ordinal);
    foreach (var ds in toc) {
      if (!names.Add(ds.Name)) {
        throw new InvalidDataException($"two datasets named '{ds.Name}'");
      }
      // A page is a whole number of values
      if (BytesPerPage % ds.ElemBytes != 0) {
        throw new InvalidDataException(
          $"pages of {BytesPerPage} bytes split values of '{ds.Name}'");
      }
      ds.PerPage = BytesPerPage / ds.ElemBytes;
    }
    ById = [.. toc];
  }

  /// <summary>Parses one dataset of the table of contents.</summary>
  /// <param name="p">
  /// Where the dataset's length begins; moved past the dataset.
  /// </param>
  /// <param name="end">The end of the header.</param>
  /// <param name="id">The dataset's place in the table.</param>
  /// <returns>The dataset, with no pages yet.</returns>
  /// <exception cref="InvalidDataException">
  /// The type is unknown, the rank is not 1 to 3, or a dimension is too
  /// large.
  /// </exception>
  static Dataset ParseDataset(ref byte* p, byte* end, uint id) {
    byte* dend = Seven.Len(ref p, end);
    string name = "";
    ulong type = 0;
    var size = new List<ulong>();
    while (p < dend) {
      ulong t = Seven.Varint(ref p, dend);
      if (t == 0x0A) {          // 1, name
        name = Seven.Str(ref p, dend);
      } else if (t == 0x10) {   // 2, type
        type = Seven.Varint(ref p, dend);
      } else if (t == 0x18) {   // 3, size, one element unpacked
        size.Add(Seven.Varint(ref p, dend));
      } else if (t == 0x1A) {   // 3, size, packed
        byte* send = Seven.Len(ref p, dend);
        while (p < send)
          size.Add(Seven.Varint(ref p, send));
      } else {
        Seven.Skip(ref p, dend, t);
      }
    }
    if (type > (ulong)SevenType.Double) {
      throw new InvalidDataException($"'{name}' of the unknown type {type}");
    }
    if (size.Count is < 1 or > 3) {
      throw new InvalidDataException($"'{name}' of rank {size.Count}");
    }
    // The first element is the items', which the header leaves at zero:
    // they are counted from the pages
    var dims = new long[size.Count];
    for (int i = 1; i < dims.Length; i++) {
      if (size[i] > int.MaxValue) {
        throw new InvalidDataException($"'{name}' of dimension {size[i]}");
      }
      dims[i] = (long)size[i];
    }
    return new Dataset(name, id, (SevenType)type, dims);
  }

  /// <summary>
  /// Reads the epilogue and the global index it points at.
  /// </summary>
  /// <remarks>
  /// The global index is taken only when all of this holds: the
  /// epilogue is at the start of the last block and carries its
  /// signature; the entries from the offset it names to the epilogue
  /// are indexes, and one carries the marker; every page belongs to a
  /// dataset and lies before the index; and each dataset's last page
  /// is where the index says. Anything else is a file to recover.
  /// </remarks>
  /// <param name="cursor">The file's entries.</param>
  /// <returns>False when the file is to be recovered.</returns>
  bool ReadGlobalIndex(EntryCursor cursor) {
    long length = cursor.Length;
    try {
      // The epilogue begins the last block: the length rounded down
      long epilogue = length / Seven.Block * Seven.Block, at;
      if (!cursor.Read(epilogue, out var entry, out _))
        return false;
      fixed (byte* e = entry) {
        var kind = Seven.Payload(e, entry.Length, out var p, out var end);
        if (kind != Seven.Kind.Epilogue)
          return false;
        at = ParseEpilogue(p, end);
      }
      if (at <= 0 || at >= length)
        return false;
      var found = new List<(uint Id, long Offset)>();
      var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
      bool marker = false;
      // A long global index is several entries, one after the other
      for (long pos = at; ;) {
        if (!cursor.Read(pos, out entry, out long next))
          return false;
        fixed (byte* e = entry) {
          var kind = Seven.Payload(e, entry.Length, out var p, out var end);
          if (kind == Seven.Kind.Epilogue)
            break;
          if (kind != Seven.Kind.Index)
            return false;
          marker |= ParseIndex(p, end, found, attributes);
        }
        pos = next;
      }
      if (!marker)
        return false;
      Check(found, length);
      var pages = Group(found);
      if (!LastPagesBegin(cursor, pages))
        return false;
      Commit(pages, attributes, at);
      return true;
    } catch (InvalidDataException) {
      // Whatever does not parse here is a reason to recover, not to fail
      return false;
    }
  }

  /// <summary>
  /// Checks that each dataset's last page begins where the index says.
  /// </summary>
  /// <remarks>
  /// A recorder that closes its file while an append is still writing
  /// can list the last page at an offset inside another entry. Reading
  /// that page would fail, so such an index is not trusted. Only the
  /// last pages are checked, which the count reads anyway; checking
  /// every page would read the whole file.
  /// </remarks>
  /// <param name="cursor">The file's entries.</param>
  /// <param name="pages">Each dataset's pages, by id.</param>
  /// <returns>False when a last page is not where it is listed.</returns>
  static bool LastPagesBegin(EntryCursor cursor, List<long>[] pages) {
    for (int id = 0; id < pages.Length; id++) {
      if (pages[id].Count == 0)
        continue;
      long offset = pages[id][^1];
      // The entry found must begin at the offset, or one byte later
      // where the offset is a block's last byte, which is padding; and
      // it must be a page of this dataset
      if (!TryEntry(cursor, offset, out var kind, out var message, out _) ||
          cursor.Begin > offset + 1 || kind != Seven.Kind.Data ||
          !TryDataId(message, out uint got) || got != id) {
        return false;
      }
    }
    return true;
  }

  /// <summary>Parses an <c>Epilogue</c> message.</summary>
  /// <param name="p">The message's first byte.</param>
  /// <param name="end">The byte after the message.</param>
  /// <returns>
  /// The global index's offset, or -1 when the signature is missing.
  /// </returns>
  static long ParseEpilogue(byte* p, byte* end) {
    long at = 0;
    bool signed = false;
    while (p < end) {
      ulong t = Seven.Varint(ref p, end);
      if (t == 0x08) {          // 1, global_index_offset
        at = (long)Math.Min(Seven.Varint(ref p, end), long.MaxValue);
      } else if (t == 0x12) {   // 2, the signature
        signed = Seven.Str(ref p, end) == Seven.EpilogueSignature;
      } else {
        Seven.Skip(ref p, end, t);
      }
    }
    return signed ? at : -1;
  }

  /// <summary>
  /// Finds the pages of a file that has no usable global index.
  /// </summary>
  /// <remarks>
  /// <para>
  /// First the running indexes: for k = 1, 2, ... the index at block
  /// k times the step, or one block later. The scan stops at the first
  /// k that has none, or one that cannot be a running index.
  /// </para>
  /// <para>
  /// Then every entry after the last running index taken, one by one: a
  /// page is added, an index or an epilogue is passed. That scan stops
  /// where an entry does not parse or the file ends inside one.
  /// </para>
  /// <para>
  /// Attributes come from the running indexes alone, so a file shorter
  /// than one step recovers none.
  /// </para>
  /// </remarks>
  /// <param name="cursor">The file's entries.</param>
  /// <exception cref="InvalidDataException">
  /// A running index lists a page of no dataset or past the file's end.
  /// </exception>
  void Recover(EntryCursor cursor) {
    long length = cursor.Length;
    var pages = new List<long>[ById.Length];
    for (int i = 0; i < pages.Length; i++)
      pages[i] = [];
    // Each dataset's last page so far, to tell a running index from
    // another kind
    var last = new long[ById.Length];
    Array.Fill(last, -1);
    var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
    var found = new List<(uint Id, long Offset)>();
    var foundAttributes = new Dictionary<string, string>();
    long scan = 0;
    long blocks = IndexStep > 0 ? length / Seven.Block : 0;
    for (long block = IndexStep; block < blocks; block += IndexStep) {
      // The index follows the page that crosses the block's start, so
      // it is the first entry beginning in that block. A page padded to
      // begin exactly there comes first, and its index a block later.
      if (!TryEntry(cursor, block * Seven.Block,
                    out var kind, out var index, out long next))
        break;
      if (kind != Seven.Kind.Index &&
          !TryEntry(cursor, (block + 1) * Seven.Block,
                    out kind, out index, out next))
        break;
      if (kind != Seven.Kind.Index)
        break;
      found.Clear();
      foundAttributes.Clear();
      if (!TryParseIndex(index, found, foundAttributes))
        break;
      Check(found, length);
      // A part of a global index can lie at such a block too: it is no
      // running index, and its pages are found by the scan below
      if (!Running(found, last))
        break;
      foreach (var (id, offset) in found) {
        pages[id].Add(offset);
        last[id] = offset;
      }
      foreach (var (key, value) in foundAttributes)
        attributes[key] = value;
      scan = next;
    }
    // The entries no running index lists
    long pos = scan, end = scan;
    while (TryEntry(cursor, pos, out var kind, out var message, out var next)) {
      if (kind == Seven.Kind.Data) {
        if (!TryDataId(message, out uint id) || id >= ById.Length)
          break;
        pages[id].Add(pos);
        end = next;
      } else if (kind == Seven.Kind.Index) {
        // Parsed to see that it is whole; its pages are in hand already
        found.Clear();
        if (!TryParseIndex(message, found, foundAttributes))
          break;
      }
      pos = next;
    }
    Commit(pages, attributes, end);
  }

  /// <summary>
  /// Tells whether an index can be a running index: it lists pages, and
  /// each lies after its dataset's last page so far.
  /// </summary>
  /// <param name="found">The index's pages.</param>
  /// <param name="last">Each dataset's last page so far, by id.</param>
  /// <returns>False for an empty index or one that goes back.</returns>
  static bool Running(List<(uint Id, long Offset)> found, long[] last) {
    if (found.Count == 0)
      return false;
    var seen = (long[])last.Clone();
    foreach (var (id, offset) in found) {
      if (offset <= seen[id])
        return false;
      seen[id] = offset;
    }
    return true;
  }

  /// <summary>
  /// Reads the entry at or after an offset and finds its message,
  /// without throwing.
  /// </summary>
  /// <param name="cursor">The file's entries.</param>
  /// <param name="offset">Where to look from.</param>
  /// <param name="kind">What the entry holds.</param>
  /// <param name="message">The message's bytes.</param>
  /// <param name="next">The file offset after the entry.</param>
  /// <returns>
  /// False where a scan stops: the file ends first, or the entry is
  /// empty or does not parse.
  /// </returns>
  static bool TryEntry(EntryCursor cursor, long offset, out Seven.Kind kind,
                       out ReadOnlySpan<byte> message, out long next) {
    kind = Seven.Kind.None;
    message = default;
    next = offset;
    try {
      if (!cursor.Read(offset, out var entry, out next))
        return false;
      if (entry.Length == 0)
        return false;
      fixed (byte* e = entry) {
        kind = Seven.Payload(e, entry.Length, out var m, out var end);
        if (kind != Seven.Kind.None) {
          message = entry.Slice((int)(m - e), (int)(end - m));
        }
      }
      return true;
    } catch (InvalidDataException) {
      return false;
    }
  }

  /// <summary>Reads the dataset id of a page, without throwing.</summary>
  /// <param name="message">The page's <c>Data</c> message.</param>
  /// <param name="id">The id.</param>
  /// <returns>False when the message does not parse.</returns>
  static bool TryDataId(ReadOnlySpan<byte> message, out uint id) {
    id = 0;
    try {
      fixed (byte* m = message)
        id = DataView.Message(m, m + message.Length).Id;
      return true;
    } catch (InvalidDataException) {
      return false;
    }
  }

  /// <summary>Parses an index, without throwing.</summary>
  /// <param name="message">The <c>Index</c> message.</param>
  /// <param name="found">Gets the index's pages, added in order.</param>
  /// <param name="attributes">Gets the index's attributes.</param>
  /// <returns>False when the message does not parse.</returns>
  static bool TryParseIndex(ReadOnlySpan<byte> message,
                            List<(uint Id, long Offset)> found,
                            Dictionary<string, string> attributes) {
    try {
      fixed (byte* m = message) {
        ParseIndex(m, m + message.Length, found, attributes);
      }
      return true;
    } catch (InvalidDataException) {
      return false;
    }
  }

  /// <summary>Parses an <c>Index</c> message.</summary>
  /// <param name="p">The message's first byte.</param>
  /// <param name="end">The byte after the message.</param>
  /// <param name="found">Gets the index's pages, added in order.</param>
  /// <param name="attributes">
  /// Gets the index's attributes, the marker left out.
  /// </param>
  /// <returns>
  /// True when the index carries the marker of the global index.
  /// </returns>
  /// <exception cref="InvalidDataException">
  /// The message is not well-formed.
  /// </exception>
  internal static bool ParseIndex(
      byte* p, byte* end, List<(uint Id, long Offset)> found,
      Dictionary<string, string> attributes) {
    bool marker = false;
    while (p < end) {
      ulong t = Seven.Varint(ref p, end);
      if (t == 0x0A) {
        // 1, a page: its dataset's id and its offset, each left out
        // when zero
        byte* dend = Seven.Len(ref p, end);
        uint id = 0;
        ulong offset = 0;
        while (p < dend) {
          ulong u = Seven.Varint(ref p, dend);
          if (u == 0x08)
            id = (uint)Seven.Varint(ref p, dend);
          else if (u == 0x10)
            offset = Seven.Varint(ref p, dend);
          else
            Seven.Skip(ref p, dend, u);
        }
        found.Add((id, (long)Math.Min(offset, long.MaxValue)));
      } else if (t == 0x12) {
        // 2, an attribute: a map entry of a key and a value
        byte* mend = Seven.Len(ref p, end);
        string key = "", value = "";
        while (p < mend) {
          ulong u = Seven.Varint(ref p, mend);
          if (u == 0x0A)
            key = Seven.Str(ref p, mend);
          else if (u == 0x12)
            value = Seven.Str(ref p, mend);
          else
            Seven.Skip(ref p, mend, u);
        }
        if (key == Seven.GlobalIndexAttribute)
          marker = true;
        else
          attributes[key] = value;
      } else {
        Seven.Skip(ref p, end, t);
      }
    }
    return marker;
  }

  /// <summary>
  /// Refuses an index that lists what the file cannot hold. The C++
  /// library fails the open on the same.
  /// </summary>
  /// <param name="found">The index's pages.</param>
  /// <param name="length">The file's length.</param>
  /// <exception cref="InvalidDataException">
  /// A page belongs to no dataset, or lies past the file's end.
  /// </exception>
  void Check(List<(uint Id, long Offset)> found, long length) {
    foreach (var (id, offset) in found) {
      if (id >= ById.Length) {
        throw new InvalidDataException($"a page of dataset {id}, unlisted");
      }
      if (offset >= length) {
        throw new InvalidDataException($"a page at {offset}, past the end");
      }
    }
  }

  /// <summary>Sorts an index's pages by dataset.</summary>
  /// <param name="found">The pages, in file order.</param>
  /// <returns>Each dataset's pages, by id, still in file order.</returns>
  List<long>[] Group(List<(uint Id, long Offset)> found) {
    var pages = new List<long>[ById.Length];
    for (int i = 0; i < pages.Length; i++)
      pages[i] = [];
    foreach (var (id, offset) in found)
      pages[id].Add(offset);
    return pages;
  }

  /// <summary>
  /// Takes the pages and attributes found as the file's.
  /// </summary>
  /// <param name="pages">Each dataset's pages, by id.</param>
  /// <param name="attributes">The attributes.</param>
  /// <param name="end">Where the data ends: the pages lie before.</param>
  /// <exception cref="InvalidDataException">
  /// Two pages share an offset, or one lies past the data's end.
  /// </exception>
  void Commit(List<long>[] pages, Dictionary<string, string> attributes,
              long end) {
    // All offsets sorted, with the data's end after them: NextStart
    // searches this for the bound of a page's entry
    var starts = new List<long>();
    foreach (var list in pages)
      starts.AddRange(list);
    starts.Sort();
    for (int i = 1; i < starts.Count; i++) {
      if (starts[i] == starts[i - 1]) {
        throw new InvalidDataException($"two pages at {starts[i]}");
      }
    }
    if (starts.Count > 0 && starts[^1] >= end) {
      throw new InvalidDataException($"a page at {starts[^1]}, past the data");
    }
    starts.Add(end);
    for (int i = 0; i < ById.Length; i++)
      ById[i].Pages = [.. pages[i]];
    foreach (var (key, value) in attributes)
      Attributes[key] = value;
    _starts = [.. starts];
  }

  /// <summary>Counts each dataset's values.</summary>
  /// <remarks>
  /// Every page but a dataset's last is full, so only the last one is
  /// read and decoded: the count is the full pages' values plus its
  /// own.
  /// </remarks>
  /// <param name="cursor">The file's entries.</param>
  /// <exception cref="InvalidDataException">
  /// A last page is cut off or does not decode.
  /// </exception>
  void Count(EntryCursor cursor) {
    var page = new byte[BytesPerPage];
    foreach (var ds in ById) {
      if (ds.Pages.Length == 0)
        continue;
      if (!cursor.Read(ds.Pages[^1], out var entry, out _)) {
        throw new InvalidDataException($"the last page of {ds.Name} is cut");
      }
      fixed (byte* e = entry)
      fixed (byte* d = page) {
        int n = Decode.Page(ds, e, entry.Length, d, ds.PerPage);
        ds.Elems = (long)(ds.Pages.Length - 1) * ds.PerPage + n;
      }
    }
  }
}
