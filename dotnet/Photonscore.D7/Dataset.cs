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

namespace Photonscore.D7;

/// <summary>
/// One dataset as the file has it: its entry in the header's table of
/// contents, and where its pages lie.
/// </summary>
/// <remarks>
/// A dataset's values, in the order appended, are cut into pages of a
/// fixed number of bytes, whatever the item's shape: an item of rank 2
/// or 3 may straddle two pages. Every page but the last is full.
/// </remarks>
internal sealed class Dataset {
  /// <summary>The name, a path from the root such as
  /// <c>/photons/x</c>.</summary>
  public readonly string Name;

  /// <summary>
  /// The id pages carry: the dataset's place in the table of contents.
  /// </summary>
  public readonly uint Id;

  /// <summary>The element type.</summary>
  public readonly SevenType Type;

  /// <summary>
  /// The shape as the header stores it: a zero for the items, which the
  /// header does not count, then an item's dimensions.
  /// </summary>
  public readonly long[] Dims;

  /// <summary>The bytes of one value.</summary>
  public readonly int ElemBytes;

  /// <summary>The values in one item.</summary>
  public readonly long ItemElems;

  /// <summary>The values a full page holds.</summary>
  public int PerPage;

  /// <summary>
  /// The file offset of each page's entry, in the order written.
  /// </summary>
  public long[] Pages = [];

  /// <summary>The values in all the pages together.</summary>
  public long Elems;

  /// <summary>Makes a dataset of a table of contents' entry.</summary>
  /// <param name="name">The name.</param>
  /// <param name="id">The place in the table of contents.</param>
  /// <param name="type">The element type.</param>
  /// <param name="dims">The shape, its first element unused.</param>
  /// <exception cref="InvalidDataException">
  /// An item has more values than an <c>int</c> counts.
  /// </exception>
  public Dataset(string name, uint id, SevenType type, long[] dims) {
    Name = name;
    Id = id;
    Type = type;
    Dims = dims;
    ElemBytes = type switch {
      SevenType.Int8 or SevenType.UInt8 => 1,
      SevenType.Int16 or SevenType.UInt16 => 2,
      SevenType.Int32 or SevenType.UInt32 or SevenType.Single => 4,
      _ => 8,
    };
    // An item's values are the product of its own dimensions, 1 at rank 1
    ItemElems = 1;
    for (int i = 1; i < dims.Length; i++) {
      ItemElems *= dims[i];
      if (ItemElems > int.MaxValue) {
        throw new InvalidDataException($"items of '{name}' too large");
      }
    }
  }

  /// <summary>
  /// The whole items the values make. A file cut mid-item counts only
  /// the complete ones.
  /// </summary>
  public long Items => ItemElems == 0 ? 0 : Elems / ItemElems;

  /// <summary>The .NET type of one value.</summary>
  public Type ClrType => Type switch {
    SevenType.Int8 => typeof(sbyte),
    SevenType.Int16 => typeof(short),
    SevenType.Int32 => typeof(int),
    SevenType.Int64 => typeof(long),
    SevenType.UInt8 => typeof(byte),
    SevenType.UInt16 => typeof(ushort),
    SevenType.UInt32 => typeof(uint),
    SevenType.UInt64 => typeof(ulong),
    SevenType.Single => typeof(float),
    _ => typeof(double),
  };

  /// <summary>
  /// What <see cref="D7File.Datasets"/> shows of the dataset: the same
  /// shape with the items counted.
  /// </summary>
  /// <returns>A new description.</returns>
  public D7DatasetInfo Info() =>
    new() { Name = Name, Type = ClrType, Dims = [Items, .. Dims[1..]] };
}
