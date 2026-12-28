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
/// Writes a new seven file, the <c>.photons</c> format: datasets are
/// created first, then items are appended to them, and attributes are
/// set at any time.
/// </summary>
/// <remarks>
/// <para>
/// Every dataset is created before the first append.
/// <see cref="D7File.Dispose()"/> or <see cref="D7File.Close"/>
/// completes the file. Until then a <see cref="D7FileReader"/> opens it
/// by recovery, so a recording can be read while it runs.
/// </para>
/// <para>
/// One writer serves several threads: every call takes its lock.
/// </para>
/// <para>
/// The file is written behind the appends. A write that fails is final:
/// the next call throws its <see cref="IOException"/>, and so does every
/// call after it. Closing the writer then releases the file without
/// writing more, and what it holds opens by recovery.
/// </para>
/// </remarks>
/// <example>
/// A dataset of single values, one of rows of 32 bytes, and an attribute:
/// <code>
/// using var writer = new D7FileWriter("recording.photons");
/// writer.CreateDataset&lt;ushort&gt;("/photons/x");
/// writer.CreateDataset&lt;byte&gt;("/tdc/rawtags/ch1", 32);
/// writer["Comment"] = "first light";
/// writer.Append(new ushort[] { 1, 2, 3 }, "/photons/x");
/// writer.Append(new byte[64], "/tdc/rawtags/ch1");
/// </code>
/// </example>
public sealed unsafe class D7FileWriter : D7File {
  /// <summary>A page's size in bytes of values, 16 KB.</summary>
  const int BytesPerPage = Seven.DefaultBytesPerPage;

  /// <summary>
  /// The bytes of file between running indexes, 8 MB.
  /// </summary>
  const long IndexBytes = (long)Seven.Block * SevenEntries.IndexStep;

  /// <summary>The lock every public call takes.</summary>
  readonly Lock _lock = new();

  /// <summary>The file's path, for messages.</summary>
  readonly string _path;

  /// <summary>The file, as a log of entries.</summary>
  readonly SevenLog _log;

  /// <summary>The datasets in the order created, which is their ids'.
  /// </summary>
  readonly List<Column> _toc = [];

  /// <summary>
  /// The datasets by name: the normalized names, and every other
  /// spelling an append has used.
  /// </summary>
  readonly Dictionary<string, Column> _byName = new(StringComparer.Ordinal);

  /// <summary>
  /// The pages written since the last running index, and all the pages
  /// written, each with its dataset's id and its offset.
  /// </summary>
  readonly List<(uint Id, long Offset)> _running = [], _global = [];

  /// <summary>
  /// The attributes set since the last running index, which the next
  /// one carries.
  /// </summary>
  readonly SortedDictionary<string, string> _runningAttributes =
    new(StringComparer.Ordinal);

  /// <summary>Where the calling thread encodes a page.</summary>
  readonly byte[] _entry = new byte[Encode.Capacity(BytesPerPage)];

  /// <summary>
  /// Whether the header is written, after which no dataset is created;
  /// and whether the writer is closed.
  /// </summary>
  bool _headerWritten, _closed;

  /// <summary>
  /// The values in full pages from which an append is encoded on
  /// several threads. Measured: below about four pages of 16-bit
  /// values, waking the threads costs more than they save.
  /// </summary>
  internal long ParallelFrom = 32_768;

  /// <summary>
  /// The pages one parallel encode takes before they are written: 8 MB
  /// of values, and a buffer of 12 MB to encode them into. Measured on
  /// a recording of 16-bit columns: 128 pages took 40 % longer, and
  /// 2,048 only 8 % less for four times the buffer.
  /// </summary>
  internal int EncodeWindow = 512;

  /// <summary>
  /// Where a window's pages are encoded, a page's room each; made at
  /// the first parallel append.
  /// </summary>
  byte[]? _encoded;

  /// <summary>
  /// Where each page of the window lies in <see cref="_encoded"/>.
  /// </summary>
  (int From, int Len)[]? _entries;

  /// <summary>
  /// A hook for tests: called as each page of a parallel encode is
  /// done.
  /// </summary>
  internal Action? PageEncoded;

  /// <summary>
  /// The size from which the global index is cut into several entries;
  /// tests lower it.
  /// </summary>
  internal long SplitAt = SevenEntries.SplitAt;

  /// <summary>
  /// A hook for tests: called with the file offset before each write
  /// reaches the file.
  /// </summary>
  internal Action<long>? BeforeWrite { set => _log.BeforeWrite = value; }

  /// <summary>Creates a new seven file for writing.</summary>
  /// <remarks>
  /// The file is shared for reading while the writer holds it.
  /// </remarks>
  /// <param name="filename">The path of the file to create.</param>
  /// <exception cref="IOException">
  /// A file exists at <paramref name="filename"/>: a writer never
  /// overwrites one.
  /// </exception>
  public D7FileWriter(string filename) {
    _path = filename;
    _log = new SevenLog(File.OpenHandle(
      filename, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
  }

  /// <summary>Gets or sets an attribute: a text value by name.</summary>
  /// <remarks>
  /// An attribute may be set at any time before the close, and set again:
  /// the last value is the file's. It is stored with the file's index,
  /// about every 8 MB of file and at the close.
  /// </remarks>
  /// <param name="attribute">The attribute's name.</param>
  /// <value>The attribute's text.</value>
  /// <exception cref="KeyNotFoundException">
  /// On get: no attribute of that name was set.
  /// </exception>
  /// <exception cref="ArgumentNullException">
  /// On set: the name or the value is <see langword="null"/>.
  /// </exception>
  /// <exception cref="ArgumentException">
  /// On set: the name and the value take more than 8 MB together as
  /// UTF-8, or the name is the one the format keeps for its index.
  /// </exception>
  /// <exception cref="ObjectDisposedException">
  /// On set: the writer is closed.
  /// </exception>
  /// <exception cref="IOException">
  /// On set: an earlier write to the file failed.
  /// </exception>
  public string this[string attribute] {
    get {
      lock (_lock)
        return _attributes[attribute];
    }
    set {
      lock (_lock) {
        Check();
        ArgumentNullException.ThrowIfNull(attribute);
        ArgumentNullException.ThrowIfNull(value);
        if (attribute == Seven.GlobalIndexAttribute) {
          throw new ArgumentException(
            "The global index's marker is no attribute.", nameof(attribute));
        }
        long bytes = Encoding.UTF8.GetByteCount(attribute) +
                     Encoding.UTF8.GetByteCount(value);
        if (bytes > Seven.MaxEntry / 2) {
          throw new ArgumentException(
            $"An attribute of {bytes} bytes; at most {Seven.MaxEntry / 2}.",
            nameof(value));
        }
        // Kept twice: all of them for the global index, and the ones
        // set lately for the next running index, which is what a file
        // that is never closed keeps of them
        _attributes[attribute] = value;
        _runningAttributes[attribute] = value;
      }
    }
  }

  /// <summary>
  /// Creates a dataset of element type <typeparamref name="T"/>.
  /// </summary>
  /// <remarks>
  /// A name is a path from the root. Slashes of either kind separate its
  /// parts, and leading, trailing and repeated ones are dropped:
  /// <c>photons/x</c>, <c>\photons\x\</c> and <c>/photons/x</c> name one
  /// dataset, which <see cref="D7File.Datasets"/> lists as
  /// <c>/photons/x</c>.
  /// </remarks>
  /// <typeparam name="T">
  /// The element type: <c>sbyte</c>, <c>short</c>, <c>int</c>,
  /// <c>long</c>, <c>byte</c>, <c>ushort</c>, <c>uint</c>, <c>ulong</c>,
  /// <c>float</c> or <c>double</c>.
  /// </typeparam>
  /// <param name="name">The dataset's name.</param>
  /// <param name="dims">
  /// An item's shape. None makes a dataset of single values, rank 1; one
  /// or two dimensions make its items rows or matrices, rank 2 or 3.
  /// </param>
  /// <exception cref="InvalidOperationException">
  /// An append was made already.
  /// </exception>
  /// <exception cref="ArgumentException">
  /// The element type is none of the ten, there are more than two
  /// dimensions, a dimension is below 1, an item has more than
  /// <see cref="int.MaxValue"/> values, the name has no part or opens
  /// with two backslashes, or a dataset of that name exists.
  /// </exception>
  /// <exception cref="ArgumentNullException">
  /// <paramref name="name"/> is <see langword="null"/>.
  /// </exception>
  /// <exception cref="ObjectDisposedException">
  /// The writer is closed.
  /// </exception>
  /// <exception cref="IOException">
  /// An earlier write to the file failed.
  /// </exception>
  public void CreateDataset<T>(string name, params int[] dims)
      where T : unmanaged =>
    CreateDataset(name, typeof(T), dims);

  /// <summary>
  /// Creates a dataset of an element type known only at run time.
  /// </summary>
  /// <remarks>
  /// A name is a path from the root. Slashes of either kind separate its
  /// parts, and leading, trailing and repeated ones are dropped:
  /// <c>photons/x</c>, <c>\photons\x\</c> and <c>/photons/x</c> name one
  /// dataset, which <see cref="D7File.Datasets"/> lists as
  /// <c>/photons/x</c>.
  /// </remarks>
  /// <param name="name">The dataset's name.</param>
  /// <param name="type">
  /// The element type: <c>sbyte</c>, <c>short</c>, <c>int</c>,
  /// <c>long</c>, <c>byte</c>, <c>ushort</c>, <c>uint</c>, <c>ulong</c>,
  /// <c>float</c> or <c>double</c>.
  /// </param>
  /// <param name="dims">
  /// An item's shape. None makes a dataset of single values, rank 1; one
  /// or two dimensions make its items rows or matrices, rank 2 or 3.
  /// </param>
  /// <exception cref="InvalidOperationException">
  /// An append was made already.
  /// </exception>
  /// <exception cref="ArgumentException">
  /// The element type is none of the ten, there are more than two
  /// dimensions, a dimension is below 1, an item has more than
  /// <see cref="int.MaxValue"/> values, the name has no part or opens
  /// with two backslashes, or a dataset of that name exists.
  /// </exception>
  /// <exception cref="ArgumentNullException">
  /// <paramref name="name"/> is <see langword="null"/>.
  /// </exception>
  /// <exception cref="ObjectDisposedException">
  /// The writer is closed.
  /// </exception>
  /// <exception cref="IOException">
  /// An earlier write to the file failed.
  /// </exception>
  public void CreateDataset(string name, Type type, params int[] dims) {
    lock (_lock) {
      Check();
      if (_headerWritten) {
        throw new InvalidOperationException(
          "Datasets are created before the first append.");
      }
      var code = Code(type) ?? throw new ArgumentException(
        $"Unsupported dataset type: {type}", nameof(type));
      if (dims.Length > 2) {
        throw new ArgumentException(
          $"A dataset of rank {dims.Length + 1}; at most 3.", nameof(dims));
      }
      long elems = 1;
      foreach (int d in dims) {
        if (d < 1) {
          throw new ArgumentException($"A dimension of {d}.", nameof(dims));
        }
        elems *= d;
      }
      if (elems > int.MaxValue) {
        throw new ArgumentException($"Items of {elems} values.", nameof(dims));
      }
      string normal = Normalize(name);
      if (_datasets.ContainsKey(normal)) {
        throw new ArgumentException(
          $"Dataset '{normal}' exists in {_path}.", nameof(name));
      }
      // The shape opens with the items, of which there are none yet.
      // The header stores a zero there; the description counts them up
      // as appends come.
      long[] shape = [0, .. dims.Select(d => (long)d)];
      var column = new Column(
        new Dataset(normal, (uint)_toc.Count, code, shape),
        new D7DatasetInfo { Name = normal, Type = type, Dims = [.. shape] });
      _toc.Add(column);
      _byName[normal] = column;
      _datasets[normal] = column.Info;
    }
  }

  /// <inheritdoc cref="Append{T}(ReadOnlySpan{T}, string, ParallelOptions)"/>
  public void Append<T>(T[] buffer, string dataset,
                        ParallelOptions? options = null)
      where T : unmanaged =>
    Append((ReadOnlySpan<T>)buffer, dataset, options);

  /// <inheritdoc cref="Append{T}(ReadOnlySpan{T}, string, ParallelOptions)"/>
  public void Append<T>(ReadOnlyMemory<T> buffer, string dataset,
                        ParallelOptions? options = null)
      where T : unmanaged =>
    Append(buffer.Span, dataset, options);

  /// <summary>Appends whole items to a dataset.</summary>
  /// <remarks>
  /// <para>
  /// An append is all or nothing: one that throws for its arguments or
  /// its token leaves the file as it was and the writer usable. The
  /// values are taken before the call returns, and the buffer is the
  /// caller's again.
  /// </para>
  /// <para>
  /// An append below about 32,000 values encodes on the calling thread,
  /// whatever the options: more threads pay only above that.
  /// </para>
  /// </remarks>
  /// <typeparam name="T">
  /// The dataset's element type, exactly: <c>short</c> does not append to
  /// a <c>ushort</c> dataset.
  /// </typeparam>
  /// <param name="buffer">
  /// The values of whole items: a multiple of
  /// <see cref="D7DatasetInfo.ItemSize"/> of them.
  /// </param>
  /// <param name="dataset">
  /// The dataset's name, in any spelling its creation takes.
  /// </param>
  /// <param name="options">
  /// <see langword="null"/> encodes on the calling thread. Options spread
  /// the encoding of a large append over up to
  /// <see cref="ParallelOptions.MaxDegreeOfParallelism"/> threads, and
  /// their token cancels the append before any of it is written.
  /// </param>
  /// <exception cref="ArgumentException">
  /// No such dataset was created, <typeparamref name="T"/> is not its
  /// element type, or <paramref name="buffer"/> does not hold whole
  /// items.
  /// </exception>
  /// <exception cref="ArgumentNullException">
  /// <paramref name="dataset"/> is <see langword="null"/>.
  /// </exception>
  /// <exception cref="OperationCanceledException">
  /// The token of <paramref name="options"/> was cancelled.
  /// </exception>
  /// <exception cref="ObjectDisposedException">
  /// The writer is closed.
  /// </exception>
  /// <exception cref="IOException">
  /// An earlier write to the file failed.
  /// </exception>
  public void Append<T>(ReadOnlySpan<T> buffer, string dataset,
                        ParallelOptions? options = null)
      where T : unmanaged {
    lock (_lock) {
      Check();
      var column = Find(dataset);
      if (typeof(T) != column.Ds.ClrType) {
        throw new ArgumentException(
          $"Dataset '{column.Ds.Name}' is of type '{column.Ds.ClrType}', " +
          $"but the provided buffer is of type '{typeof(T)}'.");
      }
      if (buffer.Length % column.Ds.ItemElems != 0) {
        throw new ArgumentException(
          $"{buffer.Length} values are no whole items of " +
          $"{column.Ds.ItemElems}.", nameof(buffer));
      }
      fixed (T* p = buffer) {
        AppendBytes(
          column, (byte*)p, (long)buffer.Length * sizeof(T), options);
      }
      column.Info.Dims[0] += buffer.Length / column.Ds.ItemElems;
    }
  }

  /// <inheritdoc/>
  protected override void Dispose(bool disposing) {
    if (!disposing)
      return;
    lock (_lock) {
      if (_closed)
        return;
      _closed = true;
      // After a failed write nothing more is written: the file stays
      // as far as it got, and recovery reads it
      try {
        if (!_log.Failed)
          Finish();
      } finally {
        _log.Dispose();
      }
    }
  }

  /// <summary>A dataset being written.</summary>
  /// <param name="ds">The dataset as the header lists it.</param>
  /// <param name="info">What <see cref="D7File.Datasets"/> shows.</param>
  sealed class Column(Dataset ds, D7DatasetInfo info) {
    /// <summary>The dataset as the header lists it.</summary>
    public readonly Dataset Ds = ds;

    /// <summary>
    /// What <see cref="D7File.Datasets"/> shows: the same shape, with
    /// the items appended so far.
    /// </summary>
    public readonly D7DatasetInfo Info = info;

    /// <summary>
    /// The name as UTF-8: the order the partial pages are written in at
    /// the close.
    /// </summary>
    public readonly byte[] Utf8Name = Encoding.UTF8.GetBytes(ds.Name);

    /// <summary>The page that is not full yet.</summary>
    public readonly byte[] Page = new byte[BytesPerPage];

    /// <summary>The bytes of <see cref="Page"/> that are filled.
    /// </summary>
    public int PageLen;
  }

  /// <summary>Appends values to a dataset, as bytes.</summary>
  /// <remarks>
  /// Pages are cut by bytes, whatever the append's size: first the
  /// bytes that complete the page left partial by the append before,
  /// then every full page, and what remains is kept as the new partial
  /// page. Appending the same values in other portions makes the same
  /// pages, and so the same file.
  /// </remarks>
  /// <param name="c">The dataset.</param>
  /// <param name="p">The values.</param>
  /// <param name="bytes">Their size in bytes.</param>
  /// <param name="options">
  /// Null to encode on the calling thread; else how many threads may
  /// encode, and the token.
  /// </param>
  void AppendBytes(Column c, byte* p, long bytes, ParallelOptions? options) {
    int head = c.PageLen > 0
      ? (int)Math.Min(BytesPerPage - c.PageLen, bytes) : 0;
    long full = (bytes - head) / BytesPerPage;
    // With enough full pages they are encoded on several threads, a
    // window of pages at a time. The first window is encoded under the
    // token before anything is written, which is what makes a cancelled
    // append leave no trace.
    int window = 0;
    if (options != null) {
      options.CancellationToken.ThrowIfCancellationRequested();
      if (full * (BytesPerPage / c.Ds.ElemBytes) >= ParallelFrom) {
        window = (int)Math.Min(full, Math.Max(1, EncodeWindow));
        EncodePages(c, p + head, window, options);
      }
    }
    EnsureHeader();
    // The pages go to the file in order, on this thread
    if (head > 0) {
      new ReadOnlySpan<byte>(p, head).CopyTo(c.Page.AsSpan(c.PageLen));
      c.PageLen += head;
      if (c.PageLen == BytesPerPage) {
        fixed (byte* page = c.Page)
          Emit(c, page, BytesPerPage);
        c.PageLen = 0;
      }
    }
    byte* at = p + head;
    if (window == 0) {
      for (long i = 0; i < full; i++)
        Emit(c, at + i * BytesPerPage, BytesPerPage);
    } else {
      // The windows after the first are encoded with no token: an
      // append that has begun to write is written whole
      ParallelOptions? rest = null;
      for (long done = 0; done < full; done += window) {
        if (done > 0) {
          rest ??= new ParallelOptions {
            MaxDegreeOfParallelism = options!.MaxDegreeOfParallelism,
            TaskScheduler = options.TaskScheduler,
          };
          window = (int)Math.Min(full - done, window);
          EncodePages(c, at + done * BytesPerPage, window, rest);
        }
        for (int i = 0; i < window; i++) {
          var (from, len) = _entries![i];
          Frame(c, _encoded.AsSpan(from, len));
        }
      }
    }
    int tail = (int)(bytes - head - full * BytesPerPage);
    new ReadOnlySpan<byte>(at + full * BytesPerPage, tail)
      .CopyTo(c.Page.AsSpan(c.PageLen));
    c.PageLen += tail;
  }

  /// <summary>
  /// Encodes a window of full pages on several threads, into the
  /// writer's own buffer.
  /// </summary>
  /// <remarks>
  /// An append is encoded a window at a time, each written before the
  /// next is encoded, so that the encoded pages fit a buffer the writer
  /// keeps. Encoding a whole large append first, into a buffer rented
  /// for each page, was measured four times slower: the buffers were
  /// more than a pool holds, and each append made them anew.
  /// </remarks>
  /// <param name="c">The dataset.</param>
  /// <param name="first">The first page's values.</param>
  /// <param name="pages">The number of pages, a window's at most.</param>
  /// <param name="options">How many threads, and the token.</param>
  /// <exception cref="OperationCanceledException">
  /// The token was cancelled.
  /// </exception>
  void EncodePages(
      Column c, byte* first, int pages, ParallelOptions options) {
    int capacity = Encode.Capacity(BytesPerPage);
    // The buffer is kept for the appends to come and grows to a window
    if (_encoded == null || _encoded.Length < pages * capacity) {
      _encoded = GC.AllocateUninitializedArray<byte>(pages * capacity);
      _entries = new (int From, int Len)[pages];
    }
    var encoded = _encoded;
    var entries = _entries!;
    Parallel.For(0, pages, options, i => {
      // Each page has a slice of its own, so the threads share nothing
      fixed (byte* b = &encoded[i * capacity]) {
        var (from, len) = Encode.Page(
          c.Ds, first + (long)i * BytesPerPage, BytesPerPage, b);
        entries[i] = (i * capacity + from, len);
      }
      PageEncoded?.Invoke();
    });
  }

  /// <summary>
  /// Encodes one page on the calling thread and writes it.
  /// </summary>
  /// <param name="c">The dataset.</param>
  /// <param name="page">The page's values.</param>
  /// <param name="bytes">Their size in bytes.</param>
  void Emit(Column c, byte* page, int bytes) {
    fixed (byte* b = _entry) {
      var (from, len) = Encode.Page(c.Ds, page, bytes, b);
      Frame(c, _entry.AsSpan(from, len));
    }
  }

  /// <summary>
  /// Writes a page's entry to the file and lists it, and writes a
  /// running index when the entry has crossed a multiple of 8 MB.
  /// </summary>
  /// <param name="c">The page's dataset.</param>
  /// <param name="entry">The page's entry.</param>
  void Frame(Column c, ReadOnlySpan<byte> entry) {
    long before = _log.Size;
    _log.Append(entry);
    _running.Add((c.Ds.Id, before));
    _global.Add((c.Ds.Id, before));
    // The running index lists the pages since the one before it and
    // carries the attributes set since. A reader of an unclosed file
    // looks for it at each multiple of 8 MB.
    if (before / IndexBytes == _log.Size / IndexBytes)
      return;
    _log.Append(SevenEntries.Index(
      _running, 0, _running.Count, Pairs(_runningAttributes)));
    _running.Clear();
    _runningAttributes.Clear();
  }

  /// <summary>
  /// Writes the header before the first page. It lists the datasets,
  /// which is why none is created after it.
  /// </summary>
  void EnsureHeader() {
    if (_headerWritten)
      return;
    _headerWritten = true;
    _log.Append(SevenEntries.Header([.. _toc.Select(c => c.Ds)]));
  }

  /// <summary>Completes the file.</summary>
  /// <remarks>
  /// In this order, which is the C++ library's: the header if nothing
  /// was appended; the partial pages, by name; the global index, every
  /// page and every attribute; zeros to the end of the block; and the
  /// epilogue, which begins the last block and names the global index's
  /// offset.
  /// </remarks>
  void Finish() {
    EnsureHeader();
    // By name means by the bytes of the UTF-8 names
    var byName = Comparer<byte[]>.Create(
      (a, b) => a.AsSpan().SequenceCompareTo(b));
    foreach (var c in _toc.OrderBy(c => c.Utf8Name, byName)) {
      if (c.PageLen == 0)
        continue;
      fixed (byte* page = c.Page)
        Emit(c, page, c.PageLen);
      c.PageLen = 0;
    }
    long at = _log.Size;
    // The marker, an attribute whose key and value are one fixed
    // string, is what tells a reader that an index is the global one
    var attributes = new SortedDictionary<string, string>(
      _attributes, StringComparer.Ordinal) {
      [Seven.GlobalIndexAttribute] = Seven.GlobalIndexAttribute,
    };
    var pairs = Pairs(attributes);
    foreach (var e in SevenEntries.GlobalIndex(_global, pairs, SplitAt)) {
      _log.Append(e);
    }
    _log.PadToBlock();
    _log.Append(SevenEntries.Epilogue(at));
    _log.Finish();
  }

  /// <summary>Turns attributes into UTF-8, in the order of the keys.
  /// </summary>
  /// <param name="attributes">The attributes, sorted.</param>
  /// <returns>Each key and value as bytes.</returns>
  static List<(byte[] Key, byte[] Value)> Pairs(
      SortedDictionary<string, string> attributes) =>
    [.. attributes.Select(a => (Encoding.UTF8.GetBytes(a.Key),
                                Encoding.UTF8.GetBytes(a.Value)))];

  /// <summary>
  /// Refuses a call on a writer that is closed or whose file has
  /// failed.
  /// </summary>
  /// <exception cref="ObjectDisposedException">The writer is closed.
  /// </exception>
  /// <exception cref="IOException">
  /// An earlier write to the file failed.
  /// </exception>
  void Check() {
    ObjectDisposedException.ThrowIf(_closed, this);
    _log.ThrowIfFailed();
  }

  /// <summary>Finds a dataset by any spelling of its name.</summary>
  /// <param name="dataset">The name.</param>
  /// <returns>The dataset.</returns>
  /// <exception cref="ArgumentException">No such dataset was created.
  /// </exception>
  Column Find(string dataset) {
    ArgumentNullException.ThrowIfNull(dataset);
    if (_byName.TryGetValue(dataset, out var column))
      return column;
    if (Normal(dataset) is not { } normal ||
        !_byName.TryGetValue(normal, out column)) {
      throw new ArgumentException(
        $"No dataset '{dataset}' in {_path}.", nameof(dataset));
    }
    // The spelling is remembered, so an append's name is normalized
    // once, not at every call
    _byName[dataset] = column;
    return column;
  }

  /// <summary>Normalizes a new dataset's name.</summary>
  /// <param name="name">The name as given.</param>
  /// <returns>The name as the file stores it.</returns>
  /// <exception cref="ArgumentException">The name names nothing.
  /// </exception>
  static string Normalize(string name) {
    ArgumentNullException.ThrowIfNull(name);
    return Normal(name) ?? throw new ArgumentException(
      $"'{name}' names no dataset under the root.", nameof(name));
  }

  /// <summary>
  /// Puts a name into the form the file stores: its parts, joined by
  /// single slashes behind a leading one.
  /// </summary>
  /// <remarks>
  /// This is how the C++ library joins a name to the root. One case
  /// differs: a name that opens with two backslashes, which that
  /// library reads as a network share, is refused here.
  /// </remarks>
  /// <param name="name">The name as given.</param>
  /// <returns>The stored form, or null when the name has no part.
  /// </returns>
  static string? Normal(string name) {
    var parts = name.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
    return parts.Length == 0 || name.StartsWith(@"\\", StringComparison.Ordinal)
      ? null : "/" + string.Join('/', parts);
  }

  /// <summary>Finds the format's code of an element type.</summary>
  /// <param name="type">The .NET type.</param>
  /// <returns>The code, or null for a type the format has not.</returns>
  static SevenType? Code(Type type) =>
    type == typeof(sbyte) ? SevenType.Int8 :
    type == typeof(short) ? SevenType.Int16 :
    type == typeof(int) ? SevenType.Int32 :
    type == typeof(long) ? SevenType.Int64 :
    type == typeof(byte) ? SevenType.UInt8 :
    type == typeof(ushort) ? SevenType.UInt16 :
    type == typeof(uint) ? SevenType.UInt32 :
    type == typeof(ulong) ? SevenType.UInt64 :
    type == typeof(float) ? SevenType.Single :
    type == typeof(double) ? SevenType.Double : null;
}
