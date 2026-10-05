using Sandbox;
using System;
using System.Linq;

/// <summary>Terrain probes for the witcher3 mount (phase 6).</summary>
public static class Tw3TerrainProbe
{
	/// <summary>
	/// tw3_terrain [world folder] [row] [col] [count] [res] - spawns count x count terrain tiles starting at (row, col) as "tw3_terrain" objects at the origin (tile vertices are in world space)
	/// and logs the bounds of the block. Example: tw3_terrain levels/prolog_village 5 5 3
	/// </summary>
	[ConCmd( "tw3_terrain" )]
	public static void Terrain( string world = "levels/prolog_village", int row = 5, int col = 5, int count = 1, int res = 256 )
	{
		var scene = Game.ActiveScene;
		if ( scene is null ) { Log.Warning( "tw3_terrain: no active scene" ); return; }

		var timer = System.Diagnostics.Stopwatch.StartNew();
		var low = new Vector3( float.MaxValue );
		var high = new Vector3( float.MinValue );
		var placed = 0;
		for ( var r = row; r < row + count; r++ )
		{
			for ( var c = col; c < col + count; c++ )
			{
				var path = $"mount://witcher3/{world.Trim( '/' )}/terrain_tiles/tile_{r}_x_{c}_res{res}.w2ter.vmdl";
				var model = Model.Load( path );
				if ( model is null || !model.IsValid() || model.IsError ) { Log.Warning( $"tw3_terrain: couldn't load {path}" ); continue; }

				var go = scene.CreateObject();
				go.Name = "tw3_terrain";
				go.Components.Create<ModelRenderer>().Model = model;
				low = Vector3.Min( low, model.Bounds.Mins );
				high = Vector3.Max( high, model.Bounds.Maxs );
				placed++;
			}
		}

		Log.Info( $"tw3_terrain: {placed} tiles in {timer.Elapsed.TotalSeconds:F1} s, bounds {low}..{high}, centre {(low + high) * 0.5f}" );
	}

	/// <summary>tw3_terrain_clear - removes the tw3_terrain objects.</summary>
	[ConCmd( "tw3_terrain_clear" )]
	public static void Clear()
	{
		foreach ( var go in Game.ActiveScene.GetAllObjects( true ).Where( o => o.Name == "tw3_terrain" ).ToList() )
			go.Destroy();
	}
}

public static class Tw3TerrainInfo
{
	/// <summary>tw3_terrain_info - logs the shader and the g_tControl, g_tMacro and ground slice textures of the first tile's materials.</summary>
	[ConCmd( "tw3_terrain_info" )]
	public static void Info()
	{
		var go = Game.ActiveScene.GetAllObjects( true ).FirstOrDefault( o => o.Name == "tw3_terrain" );
		var model = go?.Components.Get<ModelRenderer>()?.Model;
		if ( model is null ) { Log.Warning( "tw3_terrain_info: no tile" ); return; }

		foreach ( var m in model.Materials )
		{
			Log.Info( $"tw3_terrain_info: material {m.Name} shader={m.ShaderName}" );
			foreach ( var name in new[] { "g_tControl", "g_tMacro", "g_tGround0", "g_tGround5", "g_tGround30" } )
			{
				var t = m.GetTexture( name );
				Log.Info( $"  {name}: {(t is null ? "null" : $"{t.Width}x{t.Height} depth {t.Depth} {t.ImageFormat}")}" );
			}
		}
	}
}
