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
/// A seven file, the <c>.photons</c> format: datasets of numbers and
/// attributes of text, both by name. <see cref="D7FileReader"/> opens one
/// and <see cref="D7FileWriter"/> makes one.
/// </summary>
public abstract class D7File : IDisposable {
  /// <summary>Makes a file; only this assembly derives one.</summary>
  private protected D7File() { }

  /// <summary>
  /// The attributes behind <see cref="Attributes"/>, which the derived
  /// class fills.
  /// </summary>
  private protected readonly Dictionary<string, string> _attributes = [];

  /// <summary>The file's attributes: a text value by name.</summary>
  /// <remarks>
  /// A reader's are the file's as it opened. A writer's are the ones set
  /// so far; do not enumerate them while another thread sets one.
  /// </remarks>
  public IReadOnlyDictionary<string, string> Attributes => _attributes;

  /// <summary>
  /// The datasets behind <see cref="Datasets"/>, which the derived
  /// class fills.
  /// </summary>
  private protected readonly Dictionary<string, D7DatasetInfo> _datasets = [];

  /// <summary>
  /// The file's datasets by name, a name being a path from the root such
  /// as <c>/photons/x</c>.
  /// </summary>
  /// <remarks>
  /// A reader's are the file's as it opened. A writer's are the ones
  /// created so far, each with the items appended so far.
  /// </remarks>
  public IReadOnlyDictionary<string, D7DatasetInfo> Datasets => _datasets;

  /// <summary>Closes the file: the same as <see cref="Dispose()"/>.</summary>
  /// <exception cref="IOException">
  /// A writer could not write the end of its file.
  /// </exception>
  public void Close() => Dispose();

  /// <summary>
  /// Closes the file. A writer completes its file here; a second call does
  /// nothing.
  /// </summary>
  /// <exception cref="IOException">
  /// A writer could not write the end of its file.
  /// </exception>
  public void Dispose() {
    Dispose(disposing: true);
    GC.SuppressFinalize(this);
  }

  /// <summary>Releases what the file holds.</summary>
  /// <param name="disposing">
  /// True when called from <see cref="Dispose()"/>.
  /// </param>
  protected virtual void Dispose(bool disposing) { }
}
