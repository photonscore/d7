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
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;

namespace Photonscore.D7;

/// <summary>
/// Reads a seven file, the <c>.photons</c> format: ranges of its
/// datasets into the caller's buffers, on the caller's threads.
/// </summary>
/// <remarks>
/// <para>
/// A dataset is a sequence of items of one element type, and a read
/// takes a range of items. An item is one value at rank 1 and a row of
/// values at rank 2 or 3 (<see cref="D7DatasetInfo"/>).
/// </para>
/// <para>
/// The reader starts no thread. A read runs on the calling thread, or on
/// as many threads as the <see cref="ParallelOptions"/> passed to it
/// allow. One reader serves reads from several threads at once.
/// </para>
/// <para>
/// A file that is still being written opens too, with what was complete
/// when it opened; see <see cref="Recovered"/>.
/// </para>
/// </remarks>
/// <example>
/// Two columns of a recording, read in one pass through the file:
/// <code>
/// using var reader = new D7FileReader("recording.photons");
/// int n = (int)reader.Datasets["/photons/x"].Items;
/// var x = new ushort[n];
/// var y = new ushort[n];
/// reader.Read([D7Column.Of("/photons/x", x),
///              D7Column.Of("/photons/y", y)], 0, n);
/// </code>
/// </example>
public sealed unsafe class D7FileReader : D7File {
  /// <summary>
  /// The size one read of the file aims at, about 1 MB. Measured: a
  /// file that is not in the system's cache reads no faster in larger
  /// pieces, and smaller ones cost more calls.
  /// </summary>
  const int RunBytes = 1 << 20;

  /// <summary>The file's path, to open more handles on it.</summary>
  readonly string _path;

  /// <summary>The handle the file was opened with.</summary>
  readonly SafeFileHandle _file;

  /// <summary>Where the pages lie, from the open.</summary>
  readonly SevenIndex _index;

  /// <summary>The datasets by name.</summary>
  readonly Dictionary<string, Dataset> _byName = new(StringComparer.Ordinal);

  /// <summary>
  /// The handles workers have opened and are not using: kept for the
  /// next read, closed with the reader. Windows only.
  /// </summary>
  readonly ConcurrentBag<SafeFileHandle> _handles = [];

  /// <summary>Whether the reader is closed.</summary>
  volatile bool _disposed;

  /// <summary>
  /// A hook for tests: called on the worker each time a run is decoded.
  /// </summary>
  internal Action? RunDecoded;

  /// <summary>Opens a seven file for reading.</summary>
  /// <remarks>
  /// The file is shared for reading and writing, so one that a recorder
  /// still writes opens as well.
  /// </remarks>
  /// <param name="filename">The path of the file.</param>
  /// <exception cref="FileNotFoundException">
  /// There is no file at <paramref name="filename"/>.
  /// </exception>
  /// <exception cref="InvalidDataException">
  /// The file is not a seven file, or it is damaged beyond recovery.
  /// </exception>
  public D7FileReader(string filename) {
    _path = filename;
    _file = Open(filename);
    try {
      _index = SevenIndex.Open(_file, RandomAccess.GetLength(_file));
    } catch {
      _file.Dispose();
      throw;
    }
    var byName = _index.ById.OrderBy(d => d.Name, StringComparer.Ordinal);
    foreach (var ds in byName) {
      _byName[ds.Name] = ds;
      _datasets[ds.Name] = ds.Info();
    }
    foreach (var (key, value) in _index.Attributes)
      _attributes[key] = value;
  }

  /// <summary>
  /// Whether the file opened by recovery: it was never closed, or its
  /// index does not match its pages.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A file is unclosed after a crash, while its recording runs, or as a
  /// truncated copy. It opens with every complete page it holds, so
  /// datasets that were appended together may differ in length by a
  /// page.
  /// </para>
  /// <para>
  /// A writer stores the attributes about every 8 MB of file and at the
  /// close. A recovered file has the ones stored before it ends, and a
  /// file shorter than that has none.
  /// </para>
  /// </remarks>
  public bool Recovered => _index.Recovered;

  /// <summary>The value of an attribute.</summary>
  /// <param name="attribute">The attribute's name.</param>
  /// <value>The attribute's text.</value>
  /// <exception cref="KeyNotFoundException">
  /// The file has no attribute of that name.
  /// </exception>
  public string this[string attribute] => _attributes[attribute];

  /// <inheritdoc cref="Read{T}(Span{T}, string, long, int, ParallelOptions)"/>
  public void Read<T>(T[] buffer, string dataset, long offset, int items,
                      ParallelOptions? options = null) where T : unmanaged =>
    Read(buffer.AsSpan(), dataset, offset, items, options);

  /// <inheritdoc cref="Read{T}(Span{T}, string, long, int, ParallelOptions)"/>
  public void Read<T>(Memory<T> buffer, string dataset, long offset,
                      int items, ParallelOptions? options = null)
      where T : unmanaged =>
    Read(buffer.Span, dataset, offset, items, options);

  /// <summary>
  /// Reads a range of a dataset's items into a buffer.
  /// </summary>
  /// <remarks>
  /// The arguments are checked before the file is read: a call that
  /// throws for them has left the buffer alone. One that throws later has
  /// filled a part of it.
  /// </remarks>
  /// <typeparam name="T">
  /// The dataset's element type, exactly: <c>short</c> does not read a
  /// <c>ushort</c> dataset.
  /// </typeparam>
  /// <param name="buffer">
  /// Where the values go, from its first element. It must hold
  /// <paramref name="items"/> items, each of
  /// <see cref="D7DatasetInfo.ItemSize"/> values.
  /// </param>
  /// <param name="dataset">
  /// The dataset's name, as <see cref="D7File.Datasets"/> lists it.
  /// </param>
  /// <param name="offset">The first item to read.</param>
  /// <param name="items">The number of items to read.</param>
  /// <param name="options">
  /// <see langword="null"/> reads on the calling thread. Options spread
  /// the read over up to
  /// <see cref="ParallelOptions.MaxDegreeOfParallelism"/> threads, and
  /// their token cancels it between reads of about 1 MB of the file.
  /// </param>
  /// <exception cref="ArgumentException">
  /// The file has no such dataset, <typeparamref name="T"/> is not its
  /// element type, or <paramref name="buffer"/> is too short.
  /// </exception>
  /// <exception cref="ArgumentOutOfRangeException">
  /// <paramref name="offset"/> or <paramref name="items"/> is negative,
  /// or the range ends past the dataset's last item.
  /// </exception>
  /// <exception cref="InvalidDataException">
  /// A page of the file does not decode, whichever thread met it.
  /// </exception>
  /// <exception cref="OperationCanceledException">
  /// The token of <paramref name="options"/> was cancelled.
  /// </exception>
  /// <exception cref="ObjectDisposedException">
  /// The reader is closed.
  /// </exception>
  public void Read<T>(Span<T> buffer, string dataset, long offset, int items,
                      ParallelOptions? options = null) where T : unmanaged {
    var target = Aim(dataset, typeof(T), buffer.Length, offset, items);
    // The buffer stays pinned while the workers write into it
    fixed (T* p = buffer) {
      ReadTargets([target with { Dst = (nint)p }], options);
    }
  }

  /// <summary>
  /// Reads the same range of items of several datasets in one pass
  /// through the file.
  /// </summary>
  /// <remarks>
  /// The pages of all the columns are read in the order they lie in the
  /// file. Columns recorded side by side, such as a photon's x, y and
  /// time, then cost one pass through that part of the file, not one
  /// each.
  /// </remarks>
  /// <param name="columns">
  /// A <see cref="D7Column"/> for each dataset: its name and the buffer
  /// its values go to.
  /// </param>
  /// <param name="offset">The first item to read, in every column.</param>
  /// <param name="items">
  /// The number of items to read, in every column.
  /// </param>
  /// <param name="options">
  /// <see langword="null"/> reads on the calling thread. Options spread
  /// the read over up to
  /// <see cref="ParallelOptions.MaxDegreeOfParallelism"/> threads, and
  /// their token cancels it between reads of about 1 MB of the file.
  /// </param>
  /// <exception cref="ArgumentException">
  /// The file lacks a column's dataset, a column's buffer is not of the
  /// dataset's element type, or it is too short.
  /// </exception>
  /// <exception cref="ArgumentOutOfRangeException">
  /// <paramref name="offset"/> or <paramref name="items"/> is negative,
  /// or the range ends past a dataset's last item.
  /// </exception>
  /// <exception cref="InvalidDataException">
  /// A page of the file does not decode, whichever thread met it.
  /// </exception>
  /// <exception cref="OperationCanceledException">
  /// The token of <paramref name="options"/> was cancelled.
  /// </exception>
  /// <exception cref="ObjectDisposedException">
  /// The reader is closed.
  /// </exception>
  public void Read(ReadOnlySpan<D7Column> columns, long offset, int items,
                   ParallelOptions? options = null) {
    // Every column is checked before any buffer is pinned or read into
    var targets = new Target[columns.Length];
    for (int i = 0; i < columns.Length; i++) {
      var c = columns[i];
      targets[i] = Aim(c.Dataset, c.ElementType, c.Length, offset, items);
    }
    var pins = new MemoryHandle[columns.Length];
    try {
      for (int i = 0; i < columns.Length; i++) {
        pins[i] = columns[i].Pin();
        targets[i] = targets[i] with { Dst = (nint)pins[i].Pointer };
      }
      ReadTargets(targets, options);
    } finally {
      foreach (var pin in pins)
        pin.Dispose();
    }
  }

  /// <inheritdoc/>
  protected override void Dispose(bool disposing) {
    if (!disposing || _disposed)
      return;
    _disposed = true;
    while (_handles.TryTake(out var h))
      h.Dispose();
    _file.Dispose();
  }

  /// <summary>
  /// What one dataset contributes to a read: a range of its values and
  /// the memory they go to.
  /// </summary>
  /// <param name="Ds">The dataset.</param>
  /// <param name="Dst">Where the first value goes.</param>
  /// <param name="First">The first value, counted in values.</param>
  /// <param name="Count">The number of values.</param>
  readonly record struct Target(Dataset Ds, nint Dst, long First, long Count);

  /// <summary>One page a read needs.</summary>
  /// <param name="Offset">Where the page's entry begins in the file.
  /// </param>
  /// <param name="Target">The target the page is read for.</param>
  /// <param name="Page">The page's number in its dataset.</param>
  readonly record struct Work(long Offset, int Target, long Page);

  /// <summary>
  /// Pages that lie close together in the file and are fetched by one
  /// read.
  /// </summary>
  /// <param name="From">The first page, an index into the work.</param>
  /// <param name="To">The last page, an index into the work.</param>
  /// <param name="Start">Where the read begins in the file.</param>
  /// <param name="End">Where the read ends.</param>
  readonly record struct Run(int From, int To, long Start, long End);

  /// <summary>
  /// Checks one dataset's part of a read and turns items into values.
  /// </summary>
  /// <param name="dataset">The dataset's name.</param>
  /// <param name="type">The buffer's element type.</param>
  /// <param name="length">The buffer's length in values.</param>
  /// <param name="offset">The first item.</param>
  /// <param name="items">The number of items.</param>
  /// <returns>The target, its destination not yet set.</returns>
  /// <exception cref="ArgumentException">
  /// No such dataset, another element type, or a buffer too short.
  /// </exception>
  /// <exception cref="ArgumentOutOfRangeException">
  /// The range is not inside the dataset.
  /// </exception>
  /// <exception cref="ObjectDisposedException">
  /// The reader is closed.
  /// </exception>
  Target Aim(string dataset, Type type, long length, long offset, int items) {
    ObjectDisposedException.ThrowIf(_disposed, this);
    if (!_byName.TryGetValue(dataset, out var ds)) {
      throw new ArgumentException(
        $"No dataset '{dataset}' in {_path}.", nameof(dataset));
    }
    if (type != ds.ClrType) {
      throw new ArgumentException(
        $"Dataset '{dataset}' is of type '{ds.ClrType}', " +
        $"but the provided buffer is of type '{type}'.");
    }
    ArgumentOutOfRangeException.ThrowIfNegative(offset);
    ArgumentOutOfRangeException.ThrowIfNegative(items);
    // Written so that offset + items cannot overflow
    if (offset > ds.Items - items) {
      throw new ArgumentOutOfRangeException(nameof(items),
        $"Items [{offset}, {offset + items}) of '{dataset}', " +
        $"which has {ds.Items}.");
    }
    long count = items * ds.ItemElems;
    if (length < count) {
      throw new ArgumentException(
        $"A buffer of {length} for {count} values.", "buffer");
    }
    return new(ds, 0, offset * ds.ItemElems, count);
  }

  /// <summary>
  /// Reads what the targets ask for: plans the runs, then reads and
  /// decodes each, on the calling thread or on several.
  /// </summary>
  /// <param name="targets">The ranges and their destinations.</param>
  /// <param name="options">
  /// Null for the calling thread; else how many threads, and the token.
  /// </param>
  void ReadTargets(Target[] targets, ParallelOptions? options) {
    var (work, runs) = Plan(targets);
    if (runs.Count == 0)
      return;
    // A run is the unit of work: one read of the file and the decoding
    // of its pages. Runs write to different places of the destination,
    // so they need no order and no lock.
    if (options is null) {
      var w = Rent();
      try {
        foreach (var run in runs)
          ReadRun(w, run, work, targets);
      } finally {
        Return(w);
      }
      return;
    }
    // Each thread of the loop rents its buffers once and keeps them for
    // all the runs it takes
    try {
      Parallel.For(0, runs.Count, options, Rent, (r, _, w) => {
        ReadRun(w, runs[r], work, targets);
        return w;
      }, Return);
    } catch (AggregateException e) {
      // What a worker threw, as the calling thread would have thrown it
      ExceptionDispatchInfo.Throw(e.InnerExceptions[0]);
    }
  }

  /// <summary>
  /// Lists the pages the targets need, in the order they lie in the
  /// file, and cuts the list into runs of about
  /// <see cref="RunBytes"/>.
  /// </summary>
  /// <remarks>
  /// Columns that were recorded together have their pages side by side
  /// in the file. Sorting all the targets' pages by offset makes one
  /// pass through that part of the file serve them all.
  /// </remarks>
  /// <param name="targets">The ranges to read.</param>
  /// <returns>The pages, sorted by offset, and the runs over them.
  /// </returns>
  (Work[] Work, List<Run> Runs) Plan(Target[] targets) {
    var work = new List<Work>();
    for (int t = 0; t < targets.Length; t++) {
      var (ds, _, first, count) = targets[t];
      if (count == 0)
        continue;
      // The pages that hold the first and the last value wanted
      long p0 = first / ds.PerPage, p1 = (first + count - 1) / ds.PerPage;
      for (long pg = p0; pg <= p1; pg++)
        work.Add(new(ds.Pages[pg], t, pg));
    }
    work.Sort((a, b) => a.Offset.CompareTo(b.Offset));
    var runs = new List<Run>();
    for (int i = 0; i < work.Count;) {
      // A run grows page by page while it stays within RunBytes. A
      // page's entry ends where the next page of the file begins at the
      // latest, so that offset bounds the read.
      int j = i;
      long start = work[i].Offset, end = _index.NextStart(start);
      while (j + 1 < work.Count) {
        long next = _index.NextStart(work[j + 1].Offset);
        if (next - start > RunBytes)
          break;
        end = next;
        j++;
      }
      runs.Add(new(i, j, start, end));
      i = j + 1;
    }
    return ([.. work], runs);
  }

  /// <summary>
  /// Reads one run from the file and decodes its pages into their
  /// targets.
  /// </summary>
  /// <param name="w">The calling thread's buffers and handle.</param>
  /// <param name="run">The run.</param>
  /// <param name="work">The pages of the read, sorted by offset.</param>
  /// <param name="targets">The ranges and their destinations.</param>
  /// <exception cref="InvalidDataException">
  /// A page is cut off by the end of the file, or does not decode.
  /// </exception>
  void ReadRun(Worker w, Run run, Work[] work, Target[] targets) {
    int n = (int)(run.End - run.Start);
    // One page alone can be longer than the buffer
    if (w.Io.Length < n) {
      ArrayPool<byte>.Shared.Return(w.Io);
      w.Io = ArrayPool<byte>.Shared.Rent(n);
    }
    int got = Seven.ReadAt(w.Handle, w.Io.AsSpan(0, n), run.Start);
    fixed (byte* io = w.Io) {
      for (int k = run.From; k <= run.To; k++) {
        var (offset, t, page) = work[k];
        // The page's entry, in place when it is one fragment, else put
        // together in the worker's entry buffer
        int len = Seven.ReadEntry(
          io, got, run.Start, offset, ref w.Entry, out var data, out _, out _);
        if (len < 0)
          Cut(targets[t].Ds, page);
        fixed (byte* entry = w.Entry) {
          PageInto(targets[t], page, data != null ? data : entry, len, w.Page);
        }
      }
    }
    RunDecoded?.Invoke();
  }

  /// <summary>Decodes one page into its target.</summary>
  /// <remarks>
  /// A page the target wants whole is decoded straight into the
  /// caller's memory. The first and the last page of a range are
  /// usually wanted in part: they are decoded into the worker's page
  /// buffer, and the part is copied.
  /// </remarks>
  /// <param name="t">The target.</param>
  /// <param name="page">The page's number in its dataset.</param>
  /// <param name="data">The page's entry.</param>
  /// <param name="len">The entry's length.</param>
  /// <param name="buffer">The worker's page buffer.</param>
  /// <exception cref="InvalidDataException">
  /// The page does not decode, or holds fewer values than it must.
  /// </exception>
  static void PageInto(in Target t, long page, byte* data, int len,
                       byte[] buffer) {
    var ds = t.Ds;
    int perPage = ds.PerPage;
    // The page holds values [first, first + perPage); the target wants
    // [lo, hi) of them, and `at` is where value lo goes
    long first = page * perPage;
    long lo = Math.Max(t.First, first);
    long hi = Math.Min(t.First + t.Count, first + perPage);
    byte* at = (byte*)t.Dst + (lo - t.First) * ds.ElemBytes;
    if (lo == first && hi == first + perPage) {
      int whole = Decode.Page(ds, data, len, at, perPage);
      if (whole != perPage)
        Short(ds, page, whole);
      return;
    }
    fixed (byte* p = buffer) {
      int n = Decode.Page(ds, data, len, p, perPage);
      // Only a dataset's last page may be short, and not shorter than
      // what is wanted of it
      bool last = page == ds.Pages.Length - 1;
      if (n < perPage && !last || first + n < hi)
        Short(ds, page, n);
      int bytes = (int)((hi - lo) * ds.ElemBytes);
      new ReadOnlySpan<byte>(p + (lo - first) * ds.ElemBytes, bytes)
        .CopyTo(new Span<byte>(at, bytes));
    }
  }

  /// <summary>
  /// What one thread holds for the length of one read: its buffers and
  /// its file handle.
  /// </summary>
  /// <param name="handle">The handle the thread reads through.</param>
  /// <param name="bytesPerPage">A page's size in bytes of values.</param>
  sealed class Worker(SafeFileHandle handle, int bytesPerPage) {
    /// <summary>The handle the thread reads through.</summary>
    public readonly SafeFileHandle Handle = handle;

    /// <summary>Where a run's bytes are read into.</summary>
    public byte[] Io = ArrayPool<byte>.Shared.Rent(RunBytes);

    /// <summary>Where an entry of several fragments is put together.
    /// </summary>
    public byte[] Entry = new byte[64 << 10];

    /// <summary>Where a page wanted in part is decoded.</summary>
    public readonly byte[] Page = new byte[bytesPerPage];
  }

  /// <summary>Makes a thread's worker at the start of a read.</summary>
  /// <returns>The worker.</returns>
  Worker Rent() => new(TakeHandle(), _index.BytesPerPage);

  /// <summary>Takes back a thread's worker at the end of a read.
  /// </summary>
  /// <param name="w">The worker.</param>
  void Return(Worker w) {
    ArrayPool<byte>.Shared.Return(w.Io);
    GiveHandle(w.Handle);
  }

  /// <summary>Gets a file handle for a thread.</summary>
  /// <remarks>
  /// On Windows, reads through one synchronous handle wait for each
  /// other, whatever their offsets, so each thread reads through a
  /// handle of its own. Elsewhere positional reads on one handle run
  /// side by side, and all threads share the first.
  /// </remarks>
  /// <returns>The handle.</returns>
  SafeFileHandle TakeHandle() {
    if (!OperatingSystem.IsWindows())
      return _file;
    return _handles.TryTake(out var h) ? h : Open(_path);
  }

  /// <summary>Opens the file for reading.</summary>
  /// <remarks>
  /// Others may read and write it meanwhile, so a file a recorder still
  /// writes opens. They may not delete or rename it, so the path keeps
  /// naming the same file for the handles opened later.
  /// </remarks>
  /// <param name="path">The file's path.</param>
  /// <returns>The handle.</returns>
  static SafeFileHandle Open(string path) => File.OpenHandle(
    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

  /// <summary>
  /// Takes a thread's handle back: kept for the next read, or closed
  /// when the reader was closed meanwhile.
  /// </summary>
  /// <param name="h">The handle.</param>
  void GiveHandle(SafeFileHandle h) {
    if (h == _file)
      return;
    if (_disposed)
      h.Dispose();
    else
      _handles.Add(h);
  }

  /// <summary>Throws for a page the file ends inside of.</summary>
  /// <param name="ds">The page's dataset.</param>
  /// <param name="page">The page's number.</param>
  [DoesNotReturn]
  static void Cut(Dataset ds, long page) => throw new InvalidDataException(
    $"page {page} of {ds.Name} runs past the data");

  /// <summary>Throws for a page that holds too few values.</summary>
  /// <param name="ds">The page's dataset.</param>
  /// <param name="page">The page's number.</param>
  /// <param name="n">The values it holds.</param>
  [DoesNotReturn]
  static void Short(Dataset ds, long page, int n) =>
    throw new InvalidDataException(
      $"page {page} of {ds.Name} holds {n} values");
}
