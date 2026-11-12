using Sandbox;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

/// <summary>
/// World object placement probes (phase 6, docs/PLACEMENT.md). The mount serves a world's placed objects as prefabs under
/// mount://witcher3/&lt;world folder&gt;/placement/: tile_&lt;row&gt;_x_&lt;col&gt;.prefab (one per terrain tile, objects already in world space), outside.prefab and stats.prefab
/// (child names are the report lines). Cloning a tile prefab at the origin puts its objects where the game has them.
/// </summary>
public static class Tw3PlaceProbe
{
	const string Prefix = "tw3_place";

	/// <summary>The cloned prefab roots (the engine renames a clone's root, so they can't be found by name).</summary>
	static readonly List<GameObject> Spawned = new();

	static string Prefab( string world, string name ) => $"mount://witcher3/{world.Trim( '/' )}/placement/{name}.prefab";

	/// <summary>The "grid|cornerX|cornerY|tileSize|tiles|registeredRows|registeredCols" line of a world's stats prefab, or null.</summary>
	static (float CornerX, float CornerY, float TileSize, int Tiles, int Rows, int Cols)? ReadGrid( string world, List<string> lines )
	{
		var path = Prefab( world, "stats" );
		var file = PrefabFile.Load( path );
		if ( file is null ) { Log.Warning( $"tw3_place: couldn't load {path} (mount not mounted, or no terrain tiles/.w2w under {world})" ); return null; }

		var root = GameObject.GetPrefab( path );
		if ( root is null ) { Log.Warning( $"tw3_place: no prefab scene for {path}" ); return null; }

		(float, float, float, int, int, int)? grid = null;
		foreach ( var child in root.Children )
		{
			if ( child.Name.StartsWith( "grid|" ) )
			{
				var p = child.Name.Split( '|' );
				grid = (float.Parse( p[1], CultureInfo.InvariantCulture ), float.Parse( p[2], CultureInfo.InvariantCulture ), float.Parse( p[3], CultureInfo.InvariantCulture ), int.Parse( p[4] ), int.Parse( p[5] ), int.Parse( p[6] ));
			}

			lines.Add( child.Name );
		}

		return grid;
	}

	/// <summary>tw3_place_stats [world folder] - builds the world's placement table (first use takes about a second) and prints its breakdown: rows, skipped by reason, placed per source, tile grid.</summary>
	[ConCmd( "tw3_place_stats" )]
	public static void Stats( string world = "levels/prolog_village" )
	{
		var timer = System.Diagnostics.Stopwatch.StartNew();
		var lines = new List<string>();
		if ( ReadGrid( world, lines ) is null ) return;

		Log.Info( $"tw3_place_stats: {world} ({timer.Elapsed.TotalSeconds:F1} s incl. the table build on first use)" );
		foreach ( var line in lines )
			Log.Info( $"  {line.Replace( '|', ' ' )}" );
	}

	/// <summary>
	/// tw3_place_spawn [world folder] [radius metres] [centre x] [centre y] - clones the placement prefabs of the world at the origin (objects are already in world space, so the
	/// terrain tiles line up). Radius 0 spawns everything including the objects outside the terrain square; otherwise the terrain tiles within radius metres of the centre
	/// (RED world metres, default the world origin) are spawned. Logs the counts: tiles, objects spawned, objects whose model failed to load, mirrored and sheared matrices.
	/// </summary>
	[ConCmd( "tw3_place_spawn" )]
	public static void Spawn( string world = "levels/prolog_village", float radius = 0, float centreX = 0, float centreY = 0 )
	{
		var scene = Game.ActiveScene;
		if ( scene is null ) { Log.Warning( "tw3_place_spawn: no active scene" ); return; }

		var timer = System.Diagnostics.Stopwatch.StartNew();
		var lines = new List<string>();
		if ( ReadGrid( world, lines ) is not { } grid ) return;

		var cells = new List<(float Distance, string Name)>();
		for ( var row = 0; row < grid.Rows; row++ )
		{
			for ( var col = 0; col < grid.Cols; col++ )
			{
				var x = grid.CornerX + ( col + 0.5f ) * grid.TileSize - centreX;
				var y = grid.CornerY + ( row + 0.5f ) * grid.TileSize - centreY;
				var distance = MathF.Sqrt( x * x + y * y );
				if ( radius > 0 && distance > radius + grid.TileSize * 0.7072f ) continue;
				cells.Add( (distance, $"tile_{row}_x_{col}") );
			}
		}

		cells = cells.OrderBy( c => c.Distance ).ToList();
		if ( radius <= 0 ) cells.Add( (float.MaxValue, "outside") );

		int tiles = 0, objects = 0, failed = 0, mirrored = 0, sheared = 0, missing = 0, empty = 0;
		foreach ( var cell in cells )
		{
			var path = Prefab( world, cell.Name );
			var file = PrefabFile.Load( path );
			if ( file is null ) { missing++; Log.Warning( $"tw3_place_spawn: couldn't load {path}" ); continue; }

			var go = GameObject.Clone( file, new Transform( Vector3.Zero ) );
			if ( go is null ) { missing++; continue; }
			Spawned.Add( go );

			// The clone's root is renamed by the engine; the prefab scene's root keeps the mount's name.
			var statsName = GameObject.GetPrefab( path )?.Name ?? go.Name;

			// The prefab root is named "tw3_place tile R_C: N objects, F failed, M mirrored, S sheared".
			tiles++;
			var count = go.Children.Count;
			objects += count;
			if ( count == 0 ) empty++;
			var words = statsName.Replace( ",", "" ).Replace( ":", "" ).Split( ' ' );
			for ( var i = 1; i < words.Length; i++ )
			{
				if ( !int.TryParse( words[i - 1], out var n ) ) continue;
				if ( words[i] == "failed" ) failed += n;
				else if ( words[i] == "mirrored" ) mirrored += n;
				else if ( words[i] == "sheared" ) sheared += n;
			}

			if ( cells.Count <= 12 ) Log.Info( $"  {statsName}" );
		}

		Log.Info( $"tw3_place_spawn: {world} radius {radius} centre ({centreX}, {centreY}): {tiles} prefabs cloned ({empty} empty, {missing} missing), {objects} objects spawned, {failed} failed to load a model, {mirrored} mirrored, {sheared} sheared matrices, {timer.Elapsed.TotalSeconds:F1} s" );
	}

	/// <summary>tw3_place_clear - removes everything tw3_place_spawn created.</summary>
	[ConCmd( "tw3_place_clear" )]
	public static void Clear()
	{
		var scene = Game.ActiveScene;
		if ( scene is null ) return;

		var roots = Spawned.Where( o => o.IsValid() ).ToList();
		Spawned.Clear();
		var objects = 0;
		foreach ( var go in roots )
		{
			objects += go.Children.Count;
			go.Destroy();
		}

		Log.Info( $"tw3_place_clear: removed {roots.Count} prefab roots with {objects} objects" );
	}
}
