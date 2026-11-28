using System.Globalization;
using System.Text.RegularExpressions;

namespace Tw3.Formats;

/// <summary>Naming shared by the mount's foliage prefabs and <c>Tw3.Tool foliage-world</c>: which world a <c>.flyr</c> belongs to and the prefab name of its cell.</summary>
public static class FoliagePaths
{
	static readonly Regex CellFile = new( @"^foliage_(-?\d+(?:\.\d+)?)_(-?\d+(?:\.\d+)?)\.flyr$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant );

	/// <summary>
	/// Prefab name of a cell from its file name: <c>foliage_-1024.00_-256.00.flyr</c> becomes <c>cell_-1024_-256</c> (whole numbers; a fraction keeps its digits with 'p' for the point).
	/// Null when the file name does not have the foliage_{x}_{y}.flyr shape.
	/// </summary>
	public static string? CellName( string fileName )
	{
		var m = CellFile.Match( fileName );
		if ( !m.Success )
			return null;

		static string Part( string s )
		{
			var v = double.Parse( s, CultureInfo.InvariantCulture );
			return v == Math.Floor( v ) ? ((long)v).ToString( CultureInfo.InvariantCulture ) : s.Replace( '.', 'p' );
		}

		return $"cell_{Part( m.Groups[1].Value )}_{Part( m.Groups[2].Value )}";
	}

	/// <summary>The world folder (ending in '/') that owns a depot path: the longest folder holding a .w2w that is a prefix of the path, or null.</summary>
	public static string? OwnerWorld( string path, IEnumerable<string> worldFolders )
	{
		string? best = null;
		foreach ( var folder in worldFolders )
			if ( path.StartsWith( folder, StringComparison.OrdinalIgnoreCase ) && (best is null || folder.Length > best.Length) )
				best = folder;

		return best;
	}
}
