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

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Photonscore.D7;

/// <summary>A dataset's name, element type and shape.</summary>
/// <remarks>
/// A dataset is a sequence of items of one shape. At rank 1 an item is a
/// single value; at rank 2 it is a row of values, and at rank 3 a matrix.
/// </remarks>
[DebuggerDisplay("{DebuggerDisplay,nq}")]
public class D7DatasetInfo {
  /// <summary>
  /// The dataset's name: a path from the root, such as <c>/photons/x</c>.
  /// </summary>
  public string Name = "";

  /// <summary>
  /// The number of items: the length of the first dimension.
  /// </summary>
  public long Items => Dims[0];

  /// <summary>The number of dimensions, 1 to 3.</summary>
  public int Rank => Dims.Length;

  /// <summary>
  /// The element type: <c>sbyte</c>, <c>short</c>, <c>int</c>,
  /// <c>long</c>, <c>byte</c>, <c>ushort</c>, <c>uint</c>, <c>ulong</c>,
  /// <c>float</c> or <c>double</c>.
  /// </summary>
  public Type Type = typeof(void);

  /// <summary>
  /// The shape: the number of items, then an item's own dimensions at
  /// rank 2 and 3.
  /// </summary>
  public long[] Dims = [];

  /// <summary>
  /// The number of values in one item: 1 at rank 1, else the product of
  /// the item's dimensions.
  /// </summary>
  public long ItemSize => Rank switch {
    1 => 1,
    2 => Dims[1],
    _ => Dims[1] * Dims[2],
  };

  /// <summary>The size of one item in bytes.</summary>
  public int ItemBytes => (int)(ItemSize * Marshal.SizeOf(Type));

  /// <summary>
  /// What a debugger shows: the name, the type and the shape.
  /// </summary>
  private string DebuggerDisplay => Rank switch {
    1 => $"{Name}: {Type.Name}[{Dims[0]}]",
    2 => $"{Name}: {Type.Name}[{Dims[0]}, {Dims[1]}]",
    _ => $"{Name}: {Type.Name}[{Dims[0]}, {Dims[1]}, {Dims[2]}]",
  };
}
