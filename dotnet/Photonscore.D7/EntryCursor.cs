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
/// Reads entries by file offset: the header, the indexes and the
/// recovery scan go through one. Data pages do not; the reader takes
/// them in runs of its own.
/// </summary>
/// <remarks>
/// It keeps a window of the file in memory and refills it with a
/// positional read when an entry lies outside or runs past its end. Two
/// entries read one after the other usually share a window.
/// </remarks>
/// <param name="file">The file.</param>
/// <param name="length">The file's length.</param>
internal sealed unsafe class EntryCursor(SafeFileHandle file, long length) {
  /// <summary>The file's length, corrected if a read ends sooner.</summary>
  long _length = length;

  /// <summary>The window: bytes of the file from <see cref="_base"/>.
  /// </summary>
  byte[] _io = new byte[64 << 10];

  /// <summary>The file offset of the window's first byte.</summary>
  long _base;

  /// <summary>The bytes of the window that are filled.</summary>
  int _count;

  /// <summary>Where an entry of several fragments is put together.
  /// </summary>
  byte[] _entry = new byte[64 << 10];

  /// <summary>The file's length as far as the reads have shown it.
  /// </summary>
  public long Length => _length;

  /// <summary>
  /// Where the entry last read begins: the offset of its first
  /// fragment's header.
  /// </summary>
  public long Begin { get; private set; }

  /// <summary>
  /// Reads the first entry whose first fragment begins at or after an
  /// offset.
  /// </summary>
  /// <param name="offset">Where to look from.</param>
  /// <param name="entry">
  /// The entry's bytes, valid until the next call.
  /// </param>
  /// <param name="next">The file offset after the entry.</param>
  /// <returns>False when the file ends before the entry does.</returns>
  /// <exception cref="InvalidDataException">
  /// The bytes there are not a log's fragments.
  /// </exception>
  public bool Read(long offset, out ReadOnlySpan<byte> entry, out long next) {
    entry = default;
    next = offset;
    if (offset >= _length)
      return false;
    if (offset < _base || offset >= _base + _count)
      Fill(offset);
    while (true) {
      fixed (byte* io = _io) {
        int len = Seven.ReadEntry(io, _count, _base, offset, ref _entry,
                                  out var data, out next, out long begin);
        Begin = begin;
        if (len >= 0) {
          // In place in the window, or put together in _entry
          entry = data != null
            ? new ReadOnlySpan<byte>(_io, (int)(data - io), len)
            : new ReadOnlySpan<byte>(_entry, 0, len);
          return true;
        }
      }
      // The window ended first. At the file's end there is no more to
      // read; else read again from where ReadEntry asks. When that is
      // the window's own start, the entry is longer than the window,
      // which doubles.
      if (_base + _count >= _length)
        return false;
      if (next == _base)
        Array.Resize(ref _io, _io.Length * 2);
      offset = next;
      Fill(offset);
    }
  }

  /// <summary>Fills the window from an offset.</summary>
  /// <param name="offset">The window's new start.</param>
  void Fill(long offset) {
    _base = offset;
    int n = (int)Math.Min(_io.Length, _length - offset);
    _count = Seven.ReadAt(file, _io.AsSpan(0, n), offset);
    // A file that got shorter since it was opened ends here
    if (_count < n)
      _length = offset + _count;
  }
}
