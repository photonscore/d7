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

using System.Buffers;

namespace Photonscore.D7;

/// <summary>
/// A dataset and the buffer its items are read into: one column of a
/// <see cref="D7FileReader"/>'s read of several datasets in one pass.
/// </summary>
/// <remarks>
/// A column checks nothing by itself. The read that takes it checks the
/// name, the element type and the buffer's length.
/// </remarks>
public abstract class D7Column {
  /// <summary>Makes a column; only this assembly derives one.</summary>
  /// <param name="dataset">The dataset's name.</param>
  private protected D7Column(string dataset) => Dataset = dataset;

  /// <summary>The name of the dataset the column reads.</summary>
  public string Dataset { get; }

  /// <summary>The buffer's element type.</summary>
  internal abstract Type ElementType { get; }

  /// <summary>The buffer's length in values.</summary>
  internal abstract long Length { get; }

  /// <summary>
  /// Pins the buffer, so that its address holds while a read writes
  /// into it.
  /// </summary>
  /// <returns>The pin, to dispose after the read.</returns>
  internal abstract MemoryHandle Pin();

  /// <summary>A column that reads a dataset into an array.</summary>
  /// <typeparam name="T">
  /// The dataset's element type, exactly: <c>short</c> does not read a
  /// <c>ushort</c> dataset.
  /// </typeparam>
  /// <param name="dataset">
  /// The dataset's name, as <see cref="D7File.Datasets"/> lists it.
  /// </param>
  /// <param name="buffer">
  /// Where the values go, from its first element. It must hold the items
  /// the read asks for.
  /// </param>
  /// <returns>The column.</returns>
  public static D7Column Of<T>(string dataset, T[] buffer)
      where T : unmanaged => new Column<T>(dataset, buffer);

  /// <summary>
  /// A column that reads a dataset into a block of memory, which is pinned
  /// while the read runs.
  /// </summary>
  /// <typeparam name="T">
  /// The dataset's element type, exactly: <c>short</c> does not read a
  /// <c>ushort</c> dataset.
  /// </typeparam>
  /// <param name="dataset">
  /// The dataset's name, as <see cref="D7File.Datasets"/> lists it.
  /// </param>
  /// <param name="buffer">
  /// Where the values go, from its first element. It must hold the items
  /// the read asks for.
  /// </param>
  /// <returns>The column.</returns>
  public static D7Column Of<T>(string dataset, Memory<T> buffer)
      where T : unmanaged => new Column<T>(dataset, buffer);

  /// <summary>
  /// The column of one element type. The base class has no type
  /// parameter, so that columns of different types go into one list.
  /// </summary>
  /// <typeparam name="T">The element type.</typeparam>
  /// <param name="dataset">The dataset's name.</param>
  /// <param name="buffer">Where the values go.</param>
  private sealed class Column<T>(string dataset, Memory<T> buffer)
      : D7Column(dataset) where T : unmanaged {
    /// <inheritdoc/>
    internal override Type ElementType => typeof(T);

    /// <inheritdoc/>
    internal override long Length => buffer.Length;

    /// <inheritdoc/>
    internal override MemoryHandle Pin() => buffer.Pin();
  }
}
