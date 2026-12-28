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
using System.Runtime.ExceptionServices;

namespace Photonscore.D7;

/// <summary>
/// Writes entries to the file as fragments in blocks: the writing side
/// of the log that <see cref="Seven.ReadEntry"/> reads.
/// </summary>
/// <remarks>
/// <para>
/// Entries are framed into a buffer of 4 MB. A full buffer is handed to
/// a pool thread, which writes it to the file while the caller fills a
/// second one: two buffers take turns, and the caller waits only when
/// it fills one faster than the file takes the other.
/// </para>
/// <para>
/// A write that fails is final. The exception is kept and thrown from
/// the next call, and from every call after it: the file then ends at
/// its last complete write.
/// </para>
/// <para>
/// It is not thread-safe; the writer calls it under its lock.
/// </para>
/// </remarks>
internal sealed class SevenLog : IDisposable {
  /// <summary>The size of each of the two buffers.</summary>
  const int BufferBytes = 4 << 20;

  /// <summary>The file.</summary>
  readonly SafeFileHandle _file;

  /// <summary>The buffer being filled.</summary>
  byte[] _fill = ArrayPool<byte>.Shared.Rent(BufferBytes);

  /// <summary>
  /// The other buffer: being written by the pool thread, or idle.
  /// </summary>
  byte[]? _spare;

  /// <summary>The bytes of <see cref="_fill"/> that are filled.</summary>
  int _filled;

  /// <summary>The bytes handed to the file, written or under way.
  /// </summary>
  long _handed;

  /// <summary>
  /// The file's size once all is written: where the next entry begins.
  /// </summary>
  long _size;

  /// <summary>Where the next byte falls in its block.</summary>
  int _inBlock;

  /// <summary>The write under way, completed when there is none.
  /// </summary>
  Task _pending = Task.CompletedTask;

  /// <summary>The exception of the write that failed, if one did.
  /// </summary>
  ExceptionDispatchInfo? _failure;

  /// <summary>
  /// A hook for tests: called with the file offset before each write
  /// reaches the file.
  /// </summary>
  internal Action<long>? BeforeWrite;

  /// <summary>Starts a log at the beginning of an empty file.</summary>
  /// <param name="file">The file, opened for writing.</param>
  public SevenLog(SafeFileHandle file) => _file = file;

  /// <summary>
  /// The file's size once all is written: the offset the next entry
  /// gets.
  /// </summary>
  public long Size => _size;

  /// <summary>Whether a write has failed.</summary>
  public bool Failed => _failure != null || _pending.IsFaulted;

  /// <summary>Appends one entry.</summary>
  /// <remarks>
  /// The entry is cut into fragments so that none crosses a block. Each
  /// fragment follows a two-byte header: its length in bits 0 to 13,
  /// bit 14 on the entry's last fragment, bit 15 on its first.
  /// </remarks>
  /// <param name="entry">The entry's bytes.</param>
  /// <exception cref="IOException">A write to the file failed.</exception>
  public void Append(ReadOnlySpan<byte> entry) {
    Span<byte> header = stackalloc byte[2];
    bool begin = true;
    do {
      int left = Seven.Block - _inBlock;
      // A header needs two bytes. One byte left in the block is padded
      // with a zero, and the fragment begins the next block.
      if (left < 2) {
        header.Clear();
        Put(header[..left]);
        _inBlock = 0;
      }
      // As much of the entry as the block still takes. With exactly two
      // bytes left that is nothing: an empty first fragment, and the
      // entry goes on in the next block.
      int fragment = Math.Min(entry.Length, Seven.Block - _inBlock - 2);
      bool end = fragment == entry.Length;
      int h = fragment | (begin ? Seven.FragmentBegin : 0) |
              (end ? Seven.FragmentEnd : 0);
      header[0] = (byte)h;
      header[1] = (byte)(h >> 8);
      Put(header);
      Put(entry[..fragment]);
      entry = entry[fragment..];
      _inBlock = (_inBlock + 2 + fragment) & Seven.BlockMask;
      begin = false;
    } while (!entry.IsEmpty);
  }

  /// <summary>
  /// Fills the rest of the current block with zeros, so that the next
  /// entry begins a block: the epilogue does.
  /// </summary>
  /// <exception cref="IOException">A write to the file failed.</exception>
  public void PadToBlock() {
    Span<byte> zeros = stackalloc byte[256];
    zeros.Clear();
    while (_inBlock != 0) {
      int n = Math.Min(zeros.Length, Seven.Block - _inBlock);
      Put(zeros[..n]);
      _inBlock = (_inBlock + n) & Seven.BlockMask;
    }
  }

  /// <summary>
  /// Writes what is still in the buffer and waits until the file has
  /// everything.
  /// </summary>
  /// <exception cref="IOException">A write to the file failed.</exception>
  public void Finish() {
    Wait();
    try {
      if (_filled > 0)
        Write(_fill, _filled, _handed);
    } catch (Exception e) {
      _failure = ExceptionDispatchInfo.Capture(e);
      throw;
    }
    _handed += _filled;
    _filled = 0;
  }

  /// <summary>Throws the exception of a write that failed.</summary>
  /// <exception cref="IOException">A write to the file failed.</exception>
  public void ThrowIfFailed() {
    // A write that failed on the pool thread is noticed here, by the
    // next call, and kept
    if (_failure == null && _pending.IsFaulted)
      Wait();
    _failure?.Throw();
  }

  /// <summary>
  /// Waits for the write under way, gives the buffers back and closes
  /// the file. It writes nothing: <see cref="Finish"/> does.
  /// </summary>
  public void Dispose() {
    try {
      _pending.Wait();
    } catch {
      // A failure is final already, and whoever made the call after it
      // has seen it
    }
    ArrayPool<byte>.Shared.Return(_fill);
    if (_spare != null)
      ArrayPool<byte>.Shared.Return(_spare);
    _file.Dispose();
  }

  /// <summary>
  /// Copies bytes into the buffer, handing it off each time it fills.
  /// </summary>
  /// <param name="bytes">The bytes.</param>
  void Put(ReadOnlySpan<byte> bytes) {
    while (!bytes.IsEmpty) {
      int n = Math.Min(bytes.Length, _fill.Length - _filled);
      bytes[..n].CopyTo(_fill.AsSpan(_filled));
      _filled += n;
      _size += n;
      bytes = bytes[n..];
      if (_filled == _fill.Length)
        HandOff();
    }
  }

  /// <summary>
  /// Gives the full buffer to a pool thread to write, and takes the
  /// other one to fill.
  /// </summary>
  void HandOff() {
    // The other buffer is free only once its own write is done
    Wait();
    var full = _fill;
    int length = _filled;
    long at = _handed;
    _handed += length;
    _fill = _spare ?? ArrayPool<byte>.Shared.Rent(BufferBytes);
    _spare = full;
    _filled = 0;
    _pending = Task.Run(() => Write(full, length, at));
  }

  /// <summary>Writes a buffer to the file at an offset.</summary>
  /// <param name="buffer">The buffer.</param>
  /// <param name="length">The bytes of it to write.</param>
  /// <param name="at">The file offset they go to.</param>
  void Write(byte[] buffer, int length, long at) {
    BeforeWrite?.Invoke(at);
    RandomAccess.Write(_file, buffer.AsSpan(0, length), at);
  }

  /// <summary>
  /// Waits for the write under way. A failure, this one's or an earlier
  /// one's, is kept and thrown.
  /// </summary>
  void Wait() {
    _failure?.Throw();
    try {
      _pending.GetAwaiter().GetResult();
    } catch (Exception e) {
      _failure = ExceptionDispatchInfo.Capture(e);
      throw;
    }
  }
}
