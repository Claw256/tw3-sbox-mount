using Tw3.Archive;
using Tw3.CR2W;

/// <summary>
/// Tw3.Tool mat-param-stats [graph substring] [topN] [comma separated parameter names]: for every CMaterialInstance of every .w2mesh, resolves the base graph (through chains of .w2mi
/// instances; the nearest instance in the chain wins per parameter) and tallies, per graph, how often each parameter is set and its value range
/// (scalars: min / median / max; colours and vectors: per-component median; textures: count).
/// The graph's own default values are not merged in (omitted properties in a graph mean 0 / empty).
/// </summary>
static class MatParamStatsProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	sealed class Inst { public string Base = ""; public Dictionary<string, Cr2wValue> P = new(); public string Chain = ""; public bool EnableMask; }

	static Inst? ReadInstance( BundleIndex index, Cr2wFile f, int chunkIndex, Dictionary<string, Inst?> memo, int depth )
	{
		var tree = Cr2wReader.ReadChunk( f, f.Chunks[chunkIndex], out var end );
		var inst = new Inst();
		if ( tree.Get( "enableMask" ) is Cr2wScalar { Integer: not 0 } ) inst.EnableMask = true;
		string basePath = "";
		if ( tree.Get( "baseMaterial" ) is Cr2wScalar { Integer: < 0 } b ) basePath = BundleIndex.NormalizePath( f.Imports[(int)-b.Integer - 1].Path );
		else if ( tree.Get( "baseMaterial" ) is Cr2wScalar { Integer: > 0 } c ) { var sub = ReadInstance( index, f, (int)c.Integer - 1, memo, depth + 1 ); if ( sub is null ) return null; inst.Base = sub.Base; foreach ( var kv in sub.P ) inst.P[kv.Key] = kv.Value; inst.Chain = sub.Chain; }
		if ( basePath.Length > 0 )
		{
			if ( basePath.EndsWith( ".w2mg", StringComparison.OrdinalIgnoreCase ) ) inst.Base = basePath;
			else if ( depth < 6 )
			{
				if ( !memo.TryGetValue( basePath, out var parent ) )
				{
					parent = null;
					try
					{
						var pf = Cr2wFile.Parse( index.Read( basePath.Replace( (char)92, '/' ) ) );
						var ci = Enumerable.Range( 0, pf.Chunks.Count ).FirstOrDefault( x => pf.Chunks[x].TypeName == "CMaterialInstance", -1 );
						if ( ci >= 0 ) parent = ReadInstance( index, pf, ci, memo, depth + 1 );
					}
					catch { }
					memo[basePath] = parent;
				}
				if ( parent is null ) return null;
				inst.Base = parent.Base; foreach ( var kv in parent.P ) inst.P[kv.Key] = kv.Value; inst.Chain = parent.Chain + ">" + basePath;
				if ( parent.EnableMask ) inst.EnableMask = true;
			}
		}
		foreach ( var p in f.ReadParameters( f.Chunks[chunkIndex], end ) ) inst.P[p.Name] = p.Value;
		return inst;
	}

	static double Median( List<double> l ) { l.Sort(); return l[l.Count / 2]; }

	static IEnumerable<(string Comp, double V)> Numbers( Cr2wValue v )
	{
		if ( v is Cr2wScalar s && s.Text is null ) { yield return ("", s.Real); yield break; }
		if ( v is Cr2wStruct st )
			foreach ( var f in st.Fields )
				if ( f.Value is Cr2wScalar fs && f.TypeName is "Float" or "Uint8" ) yield return (f.Name, fs.Real != 0 || f.TypeName == "Float" ? fs.Real : fs.Integer);
	}

	public static int Run( string filter, int top, string[]? only = null )
	{
		using var index = BundleIndex.Open( Bundles );
		var memo = new Dictionary<string, Inst?>( StringComparer.OrdinalIgnoreCase );
		var byGraph = new Dictionary<string, List<Inst>>( StringComparer.OrdinalIgnoreCase );
		int meshes = 0, mats = 0, unresolved = 0;
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) ) )
		{
			Cr2wFile file;
			try { file = Cr2wFile.Parse( entry.Bundle.Read( entry ) ); } catch { continue; }
			meshes++;
			for ( var i = 0; i < file.Chunks.Count; i++ )
			{
				if ( file.Chunks[i].TypeName != "CMaterialInstance" ) continue;
				mats++;
				Inst? inst = null;
				try { inst = ReadInstance( index, file, i, memo, 0 ); } catch { }
				if ( inst is null || inst.Base.Length == 0 ) { unresolved++; continue; }
				if ( !byGraph.TryGetValue( inst.Base, out var l ) ) byGraph[inst.Base] = l = new();
				l.Add( inst );
			}
		}
		Console.WriteLine( $"{meshes} meshes, {mats} mesh material instances, {unresolved} without a resolvable base graph, {byGraph.Count} distinct graphs" );
		File.WriteAllLines( Path.Combine( Environment.GetEnvironmentVariable( "TW3_SCRATCH" ) ?? ".", "graph_instance_counts.tsv" ), byGraph.OrderByDescending( kv => kv.Value.Count ).Select( kv => $"{kv.Key}	{kv.Value.Count}	{kv.Value.Count( x => x.EnableMask )}" ) );
		foreach ( var (g, list) in byGraph.Where( kv => kv.Key.Contains( filter, StringComparison.OrdinalIgnoreCase ) ).OrderByDescending( kv => kv.Value.Count ).Take( top ) )
		{
			Console.WriteLine( $"== {g}: {list.Count} instances, enableMask on {list.Count( x => x.EnableMask )}" );
			var names = list.SelectMany( x => x.P.Keys ).Distinct().Where( n => only is null || only.Contains( n ) ).OrderBy( x => x, StringComparer.Ordinal );
			foreach ( var n in names )
			{
				var vals = list.Where( x => x.P.ContainsKey( n ) ).Select( x => x.P[n] ).ToList();
				var nums = vals.SelectMany( Numbers ).GroupBy( x => x.Comp ).ToList();
				string desc;
				if ( nums.Count == 0 ) desc = $"{vals.Count( v => v is Cr2wScalar { Integer: < 0 } )} textures set";
				else desc = string.Join( "  ", nums.Select( c => { var d = c.Select( x => x.V ).ToList(); var mn = d.Min(); var mx = d.Max(); return $"{( c.Key.Length > 0 ? c.Key + ":" : "" )}{mn:G4}/{Median( d ):G4}/{mx:G4}"; } ) );
				Console.WriteLine( $"   {n,-24} x{vals.Count,-6} {desc}" );
			}
		}
		return 0;
	}
}
