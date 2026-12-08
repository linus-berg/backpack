// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Processor.Galaxy.Models;

/// <summary>
///   One page of <c>.../collections/index/&lt;namespace&gt;/&lt;name&gt;/versions/</c>.
///   Galaxy returns at most 100 versions per page, newest published first.
/// </summary>
public sealed class GalaxyVersionPage {
  /// <summary>How many versions the collection has.</summary>
  public GalaxyPageMeta? meta { get; set; }

  /// <summary>Links to the other pages.</summary>
  public GalaxyPageLinks? links { get; set; }

  /// <summary>The versions on this page.</summary>
  public List<GalaxyVersionRef>? data { get; set; }
}

/// <summary>
///   The <c>meta</c> of a page.
/// </summary>
public sealed class GalaxyPageMeta {
  /// <summary>The number of versions over all pages.</summary>
  public int count { get; set; }
}

/// <summary>
///   The <c>links</c> of a page.
/// </summary>
public sealed class GalaxyPageLinks {
  /// <summary>
  ///   The next page as an absolute path on the same server, e.g.
  ///   <c>/api/v3/.../versions/?limit=100&amp;offset=100</c>, or null on the last
  ///   page.
  /// </summary>
  public string? next { get; set; }
}

/// <summary>
///   A version as a list names it.
/// </summary>
public sealed class GalaxyVersionRef {
  /// <summary>The version, e.g. <c>14.1.0</c>.</summary>
  public string? version { get; set; }
}
