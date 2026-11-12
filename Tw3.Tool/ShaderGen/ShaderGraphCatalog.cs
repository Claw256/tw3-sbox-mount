using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.CR2W;

// ShaderGraphCatalog: material graph lookup (mode, texture parameters), shader record choice and the cached shader metadata.
internal sealed class MaterialGraphInfo { public string Path = ""; public string Mode = ""; public HashSet<string> TexParams = new( StringComparer.Ordinal ); }

internal static class ShaderGraphCatalog
{
	internal static readonly string[] TextureParamTypes = { "CMaterialParameterTexture", "CMaterialParameterCube", "CMaterialParameterTextureArray" };

	internal static MaterialGraphInfo ReadGraph( BundleIndex index, string path )
	{
		var gi = new MaterialGraphInfo { Path = path };
		try
		{
			var file = Cr2wFile.Parse( index.Read( path.Replace( '\\', '/' ) ) );
			foreach ( var c in file.Chunks )
			{
				if ( c.TypeName == "CMaterialGraph" ) { var tree = Cr2wReader.ReadChunk( file, c, out _ ); if ( tree.Get( "blendMode" ) is Cr2wScalar { Text: { } m } ) gi.Mode = m; }
				else if ( TextureParamTypes.Contains( c.TypeName ) )
				{
					var p = Cr2wReader.ReadChunk( file, c, out _ );
					if ( p.Get( "parameterName" ) is Cr2wScalar { Text: { } name } ) gi.TexParams.Add( name );
				}
			}
		}
		catch { }
		return gi;
	}

	internal static ShaderMetaProbe.Rec? PickRecord( List<ShaderMetaProbe.Rec> recs, uint? tag, out string why )
	{
		why = "";
		var withPs = recs.Where( r => r.Keys[1] != 0 ).ToList();
		if ( tag is { } tg ) { var x = withPs.Where( r => r.Tag == tg ).OrderBy( r => r.Offset ).FirstOrDefault(); why = $"tag 0x{tg:X} requested"; return x; }
		var fwd = withPs.Where( r => ( r.Tag & 0xF ) == 1 ).OrderBy( r => BitOperations.PopCount( r.Tag & ~0xFu ) ).ThenBy( r => r.Tag ).ToList();
		if ( fwd.Count == 0 ) { why = "no tag with low nibble 1; tags: " + string.Join( ",", recs.Select( r => "0x" + r.Tag.ToString( "X" ) ) ); return null; }
		var pick = fwd[0];
		why = $"forward main tag 0x{pick.Tag:X} (fewest flag bits of {fwd.Count} candidates: {string.Join( ",", fwd.Take( 8 ).Select( r => "0x" + r.Tag.ToString( "X" ) ) )}); distinct forward PS keys: {fwd.Select( r => r.Keys[1] ).Distinct().Count()}";
		return pick;
	}

	internal static ShaderMetaProbe.Cache LoadCache()
	{
		var c = ShaderMetaProbe.Load();
		ShaderMetaProbe.Parse( c );
		if ( c.Stop != "" ) throw new InvalidDataException( "meta parse stopped: " + c.Stop );
		return c;
	}

	// mesh counts per blended graph (cached in the scratchpad)
	internal static Dictionary<string, (int Meshes, string Mode)> GraphMeshCounts( BundleIndex index, Dictionary<string, MaterialGraphInfo> graphs )
	{
		var cache = Path.Combine( Scratch, "alpha_mesh_counts.txt" );
		var res = new Dictionary<string, (int, string)>( StringComparer.OrdinalIgnoreCase );
		if ( File.Exists( cache ) )
		{
			foreach ( var l in File.ReadAllLines( cache ) ) { var p = l.Split( '\t' ); res[p[0]] = (int.Parse( p[1] ), p[2]); }
			return res;
		}
		var counts = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) ) )
		{
			Cr2wFile file;
			try { file = Cr2wFile.Parse( entry.Bundle.Read( entry ) ); } catch { continue; }
			foreach ( var gp in file.Imports.Select( i => BundleIndex.NormalizePath( i.Path ) ).Where( p => graphs.ContainsKey( p ) ).Distinct() ) counts[gp] = counts.GetValueOrDefault( gp ) + 1;
		}
		File.WriteAllLines( cache, counts.Select( kv => $"{kv.Key}\t{kv.Value}\t{graphs[kv.Key].Mode}" ) );
		foreach ( var kv in counts ) res[kv.Key] = (kv.Value, graphs[kv.Key].Mode);
		return res;
	}

	internal static Dictionary<string, MaterialGraphInfo> BlendedGraphs( BundleIndex index )
	{
		var cache = new Dictionary<string, MaterialGraphInfo>( StringComparer.OrdinalIgnoreCase );
		foreach ( var path in index.Files.Keys.Where( k => k.EndsWith( ".w2mg", StringComparison.OrdinalIgnoreCase ) ) )
		{
			var gi = ReadGraph( index, path );
			if ( gi.Mode == "RBM_AlphaBlend" || gi.Mode == "RBM_Addtive" ) cache[path] = gi;
		}
		return cache;
	}
}
