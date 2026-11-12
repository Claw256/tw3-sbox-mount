using Tw3.Archive;
using Tw3.Formats;

/// <summary>Offline check of the environment JSON export (envx-*), see docs\ENVIRONMENT.md.</summary>
static class EnvExportProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	/// <summary>Dispatches the envx-* commands.</summary>
	public static int Run( string[] args )
	{
		switch ( args[0] )
		{
			case "envx-json": return Json( args[1] );
			case "envx-curves": return Curves( args[1], args.Skip( 2 ).ToArray() );
			default: Console.Error.WriteLine( $"unknown envx command {args[0]}" ); return 2;
		}
	}

	// Tw3.Tool envx-json <world> - prints the JSON the mount serves at data/env/<world>.json (e.g. prolog_village)
	static int Json( string world )
	{
		using var index = BundleIndex.Open( Bundles );
		var path = index.Files.Keys.First( k => k.EndsWith( "/" + world + ".w2w", StringComparison.OrdinalIgnoreCase ) );
		var doc = EnvExport.Build( world, index.Read( path ), p => index.TryGet( p, out var f ) ? f.Bundle.Read( f ) : null );
		Console.WriteLine( System.Text.Json.JsonSerializer.Serialize( doc, new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase, WriteIndented = true } ) );
		return 0;
	}

	// Tw3.Tool envx-curves <w2w|env path> [name substring...] - every point of the matching curves
	static int Curves( string path, string[] filters )
	{
		using var index = BundleIndex.Open( Bundles );
		var data = index.Read( path );
		var list = new List<(string, DayCurve)>();
		if ( path.EndsWith( ".w2w", StringComparison.OrdinalIgnoreCase ) )
		{
			var t = W2WorldTrajectory.Parse( data );
			Console.WriteLine( $"yaw {t.YawDegrees} shift {t.SunCurveShiftFactor} moonShafts {t.MoonShaftsBeginHour}..{t.MoonShaftsEndHour}" );
			list.AddRange( t.Curves.Select( c => (c.Key, c.Value) ) );
		}
		else
			list.AddRange( W2Environment.Parse( data ).Params.Where( p => p.Kind == EnvParamKind.Curve ).Select( p => (p.Name, DayCurve.FromParam( p )) ) );

		foreach ( var (name, c) in list.Where( x => filters.Length == 0 || filters.Any( f => x.Item1.Contains( f, StringComparison.OrdinalIgnoreCase ) ) ) )
		{
			Console.WriteLine( $"{name} ({c.CurveType}, {c.Count} points)" );
			for ( var i = 0; i < c.Count; i++ )
				Console.WriteLine( $"  t {c.Times[i]:F4} h {c.Times[i] * 24:F2}  {string.Join( ", ", c.Values[i].Select( v => v.ToString( "G6" ) ) )}" );
		}

		return 0;
	}
}
