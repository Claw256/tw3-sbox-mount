using Sandbox;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>Dev probes for the witcher3 mount, driven from the console (or the sbox MCP).</summary>
public static class Tw3Probe
{
	/// <summary>tw3_tex environment/terrain_surroundings/common/textures/cave_single_rocks.xbm</summary>
	[ConCmd( "tw3_tex" )]
	public static void LoadTexture( string path )
	{
		var full = $"mount://witcher3/{path.Trim( '/' )}";
		if ( !full.EndsWith( ".vtex" ) ) full += ".vtex";

		var mount = Sandbox.Mounting.Directory.Get( "witcher3" );
		Log.Info( $"tw3_tex: mount={(mount is null ? "null" : $"installed={mount.IsInstalled} mounted={mount.IsMounted}")}" );

		var tex = Texture.Load( full );
		if ( tex is null || !tex.IsValid() )
		{
			Log.Warning( $"tw3_tex: Texture.Load returned null for {full}" );
			return;
		}

		Log.Info( $"tw3_tex: OK {full} {tex.Width}x{tex.Height} mips={tex.Mips} format={tex.ImageFormat}" );
	}

	/// <summary>
	/// tw3_layout cube|array - works out which byte order the engine expects for multi-slice textures by
	/// giving every (slice, mip) a unique colour and reading the result back.
	/// </summary>
	[ConCmd( "tw3_layout" )]
	public static void Layout( string kind = "array" )
	{
		const int size = 8, mips = 4;
		var slices = kind == "cube" ? 6 : 3;

		// Unique colour per (slice, mip): R encodes the slice, G the mip.
		byte[] Fill( int slice, int mip )
		{
			var dim = size >> mip;
			var bytes = new byte[dim * dim * 4];
			for ( var i = 0; i < dim * dim; i++ )
			{
				bytes[i * 4] = (byte)(40 + slice * 30);
				bytes[i * 4 + 1] = (byte)(40 + mip * 50);
				bytes[i * 4 + 2] = 200;
				bytes[i * 4 + 3] = 255;
			}
			return bytes;
		}

		var names = new[] { "slice-major, big mip first", "slice-major, small mip first", "mip-major, big mip first", "mip-major, small mip first" };

		for ( var h = 0; h < 4; h++ )
		{
			var data = new List<byte>();
			var mipOrder = (h == 0 || h == 2) ? Enumerable.Range( 0, mips ) : Enumerable.Range( 0, mips ).Reverse();

			if ( h < 2 )
				foreach ( var s in Enumerable.Range( 0, slices ) ) foreach ( var m in mipOrder ) data.AddRange( Fill( s, m ) );
			else
				foreach ( var m in mipOrder ) foreach ( var s in Enumerable.Range( 0, slices ) ) data.AddRange( Fill( s, m ) );

			Texture tex;
			try
			{
				tex = kind == "cube"
					? Texture.CreateCube( size, size ).WithMips( mips ).WithData( data.ToArray() ).Finish()
					: Texture.CreateArray( size, size, slices ).WithMips( mips ).WithData( data.ToArray() ).Finish();
			}
			catch ( Exception e )
			{
				Log.Warning( $"tw3_layout[{names[h]}]: create failed: {e.Message}" );
				continue;
			}

			var hits = 0;
			var report = new List<string>();
			for ( var m = 0; m < mips; m++ )
			{
				var dim = size >> m;
				var buf = new Color32[dim * dim * slices];
				try
				{
					tex.GetPixels3D( (0, 0, 0, dim, dim, slices), m, buf.AsSpan(), ImageFormat.RGBA8888 );
				}
				catch ( Exception e )
				{
					report.Add( $"m{m}:err({e.Message})" );
					continue;
				}

				for ( var s = 0; s < slices; s++ )
				{
					var px = buf[s * dim * dim];
					var ok = px.r == 40 + s * 30 && px.g == 40 + m * 50;
					if ( ok ) hits++;
					if ( !ok && report.Count < 6 ) report.Add( $"s{s}m{m}=({px.r},{px.g})" );
				}
			}

			Log.Info( $"tw3_layout[{kind}] {names[h]}: {hits}/{slices * mips} correct {(hits == slices * mips ? "<== MATCH" : string.Join( " ", report ))}" );
		}
	}

	/// <summary>tw3_snd sounds/combat/12345.wem - loads a mounted sound and logs what the engine made of it.</summary>
	[ConCmd( "tw3_snd" )]
	public static void LoadSound( string path )
	{
		var full = $"mount://witcher3/{path.Trim( '/' )}";
		if ( !full.EndsWith( ".vsnd" ) ) full += ".vsnd";

		var sound = SoundFile.Load( full );
		if ( sound is null || !sound.IsValid )
		{
			Log.Warning( $"tw3_snd: SoundFile.Load returned null for {full}" );
			return;
		}

		Log.Info( $"tw3_snd: OK {full} {SafeDuration( sound ):0.00}s {SafeInfo( sound )} playable={sound.IsValidForPlayback}" );
	}

	// Runtime-created sound files (what mounts make) don't have their VSound_t set, so Duration/Channels/Rate can throw.
	static float SafeDuration( SoundFile s )
	{
		try { return s.Duration; } catch { return -1; }
	}

	static string SafeInfo( SoundFile s )
	{
		try { return $"{s.Channels}ch {s.Rate}Hz"; } catch { return "(no format info)"; }
	}

	/// <summary>tw3_sndsweep 300 [pathFilter] - loads evenly spaced mounted sounds and tallies what loads.</summary>
	[ConCmd( "tw3_sndsweep" )]
	public static void SoundSweep( int samples = 300, string filter = "" )
	{
		var mount = Sandbox.Mounting.Directory.Get( "witcher3" );
		if ( mount is null || !mount.IsMounted ) { Log.Warning( "tw3_sndsweep: not mounted" ); return; }

		var all = mount.GetAll( Sandbox.Mounting.ResourceType.Sound ).Where( r => filter == "" || r.Path.Contains( filter, StringComparison.OrdinalIgnoreCase ) ).ToList();
		var step = Math.Max( 1, all.Count / Math.Max( 1, samples ) );
		int ok = 0, bad = 0;
		double seconds = 0;
		var channels = new Dictionary<int, int>();
		var rates = new Dictionary<int, int>();

		for ( var i = 0; i < all.Count; i += step )
		{
			var s = SoundFile.Load( all[i].Path );
			if ( s is null || !s.IsValid )
			{
				if ( ++bad <= 10 ) Log.Warning( $"tw3_sndsweep: FAIL {all[i].Path}" );
				continue;
			}

			if ( !s.IsValidForPlayback )
			{
				if ( ++bad <= 10 ) Log.Warning( $"tw3_sndsweep: not playable {all[i].Path}" );
				continue;
			}

			ok++;
			var d = SafeDuration( s );
			if ( d > 0 ) seconds += d;
			var key = SafeInfo( s );
			channels[key.GetHashCode()] = channels.GetValueOrDefault( key.GetHashCode() ) + 1;
		}

		Log.Info( $"tw3_sndsweep[{filter}]: {all.Count} registered, every {step}: ok={ok} failed={bad} totalAudio={seconds:0}s channels=[{string.Join( ", ", channels.Select( c => $"{c.Key}:{c.Value}" ) )}] rates=[{string.Join( ", ", rates.Select( c => $"{c.Key}:{c.Value}" ) )}]" );
	}

	/// <summary>
	/// tw3_cubecheck 20 [pathFilter] - for RGBA8 cube maps, reads back every face at every mip and checks the average
	/// colour of each face stays put across mips. A wrong mip or face order would make it jump.
	/// </summary>
	[ConCmd( "tw3_cubecheck" )]
	public static void CubeCheck( int count = 20, string filter = ".w2l" )
	{
		var mount = Sandbox.Mounting.Directory.Get( "witcher3" );
		if ( mount is null || !mount.IsMounted ) { Log.Warning( "tw3_cubecheck: not mounted" ); return; }

		var candidates = mount.GetAll( Sandbox.Mounting.ResourceType.Texture ).Where( r => r.Path.Contains( filter, StringComparison.OrdinalIgnoreCase ) ).ToList();
		var step = Math.Max( 1, candidates.Count / Math.Max( 1, count * 4 ) );
		int checkedCount = 0, loaded = 0, notCube = 0, readFailed = 0;
		float worstOverall = 0;
		string worstPath = "";
		var formats = new Dictionary<string, int>();

		for ( var i = 0; i < candidates.Count && checkedCount < count; i += step )
		{
			var path = candidates[i].Path;
			var tex = Texture.Load( path );
			if ( tex is null || !tex.IsValid ) continue;
			loaded++;

			var fmt = $"{tex.ImageFormat} depth={tex.Depth} mips={tex.Mips}";
			formats[fmt] = formats.GetValueOrDefault( fmt ) + 1;

			if ( tex.Depth != 6 || tex.ImageFormat != ImageFormat.RGBA8888 ) { notCube++; continue; }

			// Mean colour per face at each mip.
			var means = new List<float[]>(); // [mip] -> 6 faces x 3 channels
			try
			{
				for ( var m = 0; m < tex.Mips; m++ )
				{
					var dim = Math.Max( 1, tex.Width >> m );
					var buf = new Color32[dim * dim * 6];
					tex.GetPixels3D( (0, 0, 0, dim, dim, 6), m, buf.AsSpan(), ImageFormat.RGBA8888 );

					var row = new float[18];
					for ( var f = 0; f < 6; f++ )
					{
						double r = 0, g = 0, b = 0;
						for ( var p = 0; p < dim * dim; p++ )
						{
							var c = buf[f * dim * dim + p];
							r += c.r; g += c.g; b += c.b;
						}
						row[f * 3] = (float)(r / (dim * dim));
						row[f * 3 + 1] = (float)(g / (dim * dim));
						row[f * 3 + 2] = (float)(b / (dim * dim));
					}
					means.Add( row );
				}
			}
			catch ( Exception e )
			{
				if ( ++readFailed <= 3 ) Log.Warning( $"tw3_cubecheck: readback failed for {path}: {e.Message}" );
				continue;
			}

			checkedCount++;
			float worst = 0;
			for ( var m = 1; m < means.Count; m++ )
				for ( var k = 0; k < 18; k++ )
					worst = Math.Max( worst, Math.Abs( means[m][k] - means[0][k] ) );

			if ( worst > worstOverall ) { worstOverall = worst; worstPath = path; }
		}

		Log.Info( $"tw3_cubecheck[{filter}]: loaded {loaded}, RGBA8 cubes checked {checkedCount}, not RGBA8 cube {notCube}, readback failed {readFailed}; worst mean-colour drift across mips = {worstOverall:0.0}/255 ({worstPath}); formats=[{string.Join( "; ", formats.Select( f => $"{f.Key}:{f.Value}" ) )}]" );
	}

	/// <summary>tw3_play sounds/combat/12345.wem - plays a mounted sound (use in play mode) and reports whether the engine is playing it.</summary>
	[ConCmd( "tw3_play" )]
	public static void PlaySound( string path )
	{
		var full = $"mount://witcher3/{path.Trim( '/' )}";
		if ( !full.EndsWith( ".vsnd" ) ) full += ".vsnd";

		var file = SoundFile.Load( full );
		if ( file is null || !file.IsValid ) { Log.Warning( $"tw3_play: couldn't load {full}" ); return; }

		var handle = Sound.PlayFile( file );
		Log.Info( $"tw3_play: {full} handle valid={handle.IsValid()} playing={handle.IsPlaying}" );
	}

	/// <summary>tw3_r16test - creates R16F 2D and cube textures filled with 0.5 (half 0x3800) and reads them back, to see whether R16F readback works at all.</summary>
	[ConCmd( "tw3_r16test" )]
	public static void R16Test()
	{
		const int dim = 8;
		var bytes = new byte[dim * dim * 6 * 2];
		for ( var i = 0; i < bytes.Length; i += 2 ) { bytes[i] = 0x00; bytes[i + 1] = 0x38; } // 0x3800 = 0.5

		var cube = Texture.CreateCube( dim, dim, ImageFormat.R16F ).WithData( bytes ).WithStaticUsage().Finish();
		var cubeRaw = new ushort[dim * dim * 6];
		cube.GetPixels3D( (0, 0, 0, dim, dim, 6), 0, cubeRaw.AsSpan(), ImageFormat.R16F );
		Log.Info( $"tw3_r16test: cube R16F readback first values: {cubeRaw[0]:X4} {cubeRaw[1]:X4} {cubeRaw[dim * dim * 3]:X4} (expect 3800)" );

		var flat = Texture.Create( dim, dim, ImageFormat.R16F ).WithData( bytes.AsSpan( 0, dim * dim * 2 ).ToArray() ).WithStaticUsage().Finish();
		var flatRaw = new ushort[dim * dim];
		flat.GetPixels( (0, 0, dim, dim), 0, 0, flatRaw.AsSpan(), ImageFormat.R16F );
		Log.Info( $"tw3_r16test: 2D R16F readback first values: {flatRaw[0]:X4} {flatRaw[1]:X4} (expect 3800)" );

		var rgba = new Color32[dim * dim * 6];
		cube.GetPixels3D( (0, 0, 0, dim, dim, 6), 0, rgba.AsSpan(), ImageFormat.RGBA8888 );
		Log.Info( $"tw3_r16test: cube R16F as RGBA8 readback: {rgba[0].r}/{rgba[0].g}/{rgba[0].b} (127 expected if converted)" );
	}

	/// <summary>tw3_cubemeans path - prints each face's mean RGB at every mip as the engine holds it (RGBA8 cubes).</summary>
	[ConCmd( "tw3_cubemeans" )]
	public static void CubeMeans( string path )
	{
		var full = $"mount://witcher3/{path.Trim( '/' )}";
		if ( !full.EndsWith( ".vtex" ) ) full += ".vtex";

		var tex = Texture.Load( full );
		if ( tex is null || !tex.IsValid || tex.Depth != 6 ) { Log.Warning( $"tw3_cubemeans: not a loadable cube: {full}" ); return; }

		// Half-float cubes can't be read back as RGBA8, so read the raw 16-bit values and decode them here.
		if ( tex.ImageFormat == ImageFormat.R16F )
		{
			var dim0 = tex.Width;
			var raw = new ushort[dim0 * dim0 * 6];
			tex.GetPixels3D( (0, 0, 0, dim0, dim0, 6), 0, raw.AsSpan(), ImageFormat.R16F );

			for ( var f = 0; f < 6; f++ )
			{
				double sum = 0;
				for ( var p = 0; p < dim0 * dim0; p++ ) sum += (double)BitConverter.UInt16BitsToHalf( raw[f * dim0 * dim0 + p] ) * 255;
				Log.Info( $"tw3_cubemeans face {f}: R mean {sum / (dim0 * dim0):0.0} (R16F), first raw {raw[f * dim0 * dim0]:X4} {raw[f * dim0 * dim0 + 1]:X4} {raw[f * dim0 * dim0 + 2]:X4}, mid raw {raw[f * dim0 * dim0 + dim0 * dim0 / 2]:X4}" );
			}
			return;
		}

		for ( var f = 0; f < 6; f++ )
		{
			var parts = new List<string>();
			for ( var m = 0; m < tex.Mips; m++ )
			{
				var dim = Math.Max( 1, tex.Width >> m );
				var buf = new Color32[dim * dim * 6];
				tex.GetPixels3D( (0, 0, 0, dim, dim, 6), m, buf.AsSpan(), ImageFormat.RGBA8888 );

				double r = 0, g = 0, b = 0;
				for ( var p = 0; p < dim * dim; p++ )
				{
					var c = buf[f * dim * dim + p];
					r += c.r; g += c.g; b += c.b;
				}
				var n = dim * dim;
				parts.Add( $"{r / n:0}/{g / n:0}/{b / n:0}" );
			}
			Log.Info( $"tw3_cubemeans face {f}: {string.Join( "  ", parts )}" );
		}
	}

	/// <summary>tw3_pcmtest - makes sine-wave sounds of various lengths/channels via SoundFile.FromPcm and reports which are playable.</summary>
	[ConCmd( "tw3_pcmtest" )]
	public static void PcmTest()
	{
		var results = new List<string>();
		foreach ( var channels in new[] { 1, 2 } )
		foreach ( var seconds in new[] { 0.1f, 1f, 5f, 8f, 9.5f, 10.5f, 15f, 30f } )
		{
			const int rate = 48000;
			var frames = (int)(seconds * rate);
			var bytes = new byte[frames * channels * 2];
			for ( var i = 0; i < frames; i++ )
			for ( var c = 0; c < channels; c++ )
			{
				var v = (short)(Math.Sin( i * 2 * Math.PI * 440 / rate ) * 12000);
				var at = (i * channels + c) * 2;
				bytes[at] = (byte)(v & 0xFF);
				bytes[at + 1] = (byte)((v >> 8) & 0xFF);
			}

			var name = $"mount://witcher3/test/pcm_{channels}ch_{seconds}s_{Guid.NewGuid():N}.vsnd";
			var sf = SoundFile.FromPcm( name, bytes, new SoundFile.PcmOptions { Channels = channels, Rate = rate, Bits = 16 } );
			results.Add( $"{channels}ch/{seconds}s={(sf is null ? "null" : sf.IsValidForPlayback ? "ok" : "NOT")}" );
		}

		Log.Info( $"tw3_pcmtest: {string.Join( "  ", results )}" );
	}

	/// <summary>tw3_shadertest path - tries Material.Create with a shader path (phase 4 shader question).</summary>
	[ConCmd( "tw3_shadertest" )]
	public static void ShaderTest( string path = "shaders/tw3_probe.shader" )
	{
		var mat = Material.Create( "tw3_probe", path );
		Log.Info( $"tw3_shadertest: {path} -> {(mat is null || !mat.IsValid() ? "null/invalid" : "ok")}" );
	}

	/// <summary>tw3_show x.xbm [x y z] - drops a fullbright sprite of a mounted texture into the active scene.</summary>
	[ConCmd( "tw3_show" )]
	public static void Show( string path, float x = 0, float y = 0, float z = 64 )
	{
		var full = $"mount://witcher3/{path.Trim( '/' )}";
		if ( !full.EndsWith( ".vtex" ) ) full += ".vtex";

		var tex = Texture.Load( full );
		if ( tex is null || !tex.IsValid() )
		{
			Log.Warning( $"tw3_show: couldn't load {full}" );
			return;
		}

		var scene = Game.ActiveScene;
		if ( scene is null )
		{
			Log.Warning( "tw3_show: no active scene" );
			return;
		}

		var go = scene.CreateObject();
		go.Name = "tw3_show";
		go.WorldPosition = new Vector3( x, y, z );

		var sprite = go.Components.Create<SpriteRenderer>();
		sprite.Sprite = Sprite.FromTexture( tex );
		sprite.Size = new Vector2( 100, 100 );
		sprite.Lighting = false;
		sprite.Billboard = SpriteRenderer.BillboardMode.None;

		Log.Info( $"tw3_show: placed {full} ({tex.Width}x{tex.Height}) at {go.WorldPosition}" );
	}

	/// <summary>tw3_texsweep 200 - loads every Nth-spaced sample of the mount's textures and tallies formats and failures.</summary>
	[ConCmd( "tw3_texsweep" )]
	public static void TextureSweep( int samples = 200, string filter = "" )
	{
		var mount = Sandbox.Mounting.Directory.Get( "witcher3" );
		if ( mount is null || !mount.IsMounted )
		{
			Log.Warning( "tw3_texsweep: witcher3 isn't mounted" );
			return;
		}

		var all = mount.GetAll( Sandbox.Mounting.ResourceType.Texture ).Where( r => filter == "" || r.Path.Contains( filter, StringComparison.OrdinalIgnoreCase ) ).ToList();
		var step = Math.Max( 1, all.Count / Math.Max( 1, samples ) );
		var formats = new Dictionary<string, int>();
		int ok = 0, bad = 0;

		for ( var i = 0; i < all.Count; i += step )
		{
			var path = all[i].Path;
			var tex = Texture.Load( path );

			if ( tex is null || !tex.IsValid() )
			{
				if ( ++bad <= 15 ) Log.Warning( $"tw3_texsweep: FAIL {path}" );
				continue;
			}

			ok++;
			var key = $"{tex.ImageFormat}{(tex.Depth > 1 ? $"x{tex.Depth}" : "")}";
			formats[key] = formats.GetValueOrDefault( key ) + 1;
		}

		Log.Info( $"tw3_texsweep[{filter}]: {all.Count} registered, sampled every {step}: ok={ok} failed={bad} formats=[{string.Join( ", ", formats.Select( f => $"{f.Key}:{f.Value}" ) )}]" );
	}

	/// <summary>tw3_model path.w2mesh [x y z yaw] - spawns a mounted mesh (play mode) with a ModelRenderer.</summary>
	[ConCmd( "tw3_model" )]
	public static void ShowModel( string path, float x = 0, float y = 0, float z = 0, float yaw = 0 )
	{
		var full = $"mount://witcher3/{path.Trim( '/' )}";
		if ( !full.EndsWith( ".vmdl" ) ) full += ".vmdl";

		var model = Model.Load( full );
		if ( model is null || !model.IsValid() || model.IsError )
		{
			Log.Warning( $"tw3_model: couldn't load {full}" );
			return;
		}

		var scene = Game.ActiveScene;
		if ( scene is null )
		{
			Log.Warning( "tw3_model: no active scene" );
			return;
		}

		var go = scene.CreateObject();
		go.Name = "tw3_model";
		go.WorldPosition = new Vector3( x, y, z );
		go.WorldRotation = Rotation.FromYaw( yaw );
		var renderer = go.Components.Create<ModelRenderer>();
		renderer.Model = model;

		Log.Info( $"tw3_model: placed {full} bounds {model.Bounds.Mins}..{model.Bounds.Maxs} materials={model.Materials.Count()} at {go.WorldPosition}" );
	}

	/// <summary>tw3_modelsweep 300 [filter] - loads evenly spaced samples of the mount's models and counts valid ones.</summary>
	[ConCmd( "tw3_modelsweep" )]
	public static void ModelSweep( int samples = 300, string filter = "" )
	{
		var mount = Sandbox.Mounting.Directory.Get( "witcher3" );
		if ( mount is null || !mount.IsMounted )
		{
			Log.Warning( "tw3_modelsweep: witcher3 isn't mounted" );
			return;
		}

		var all = mount.GetAll( Sandbox.Mounting.ResourceType.Model ).Where( r => filter == "" || r.Path.Contains( filter, StringComparison.OrdinalIgnoreCase ) ).ToList();
		var step = Math.Max( 1, all.Count / Math.Max( 1, samples ) );
		int ok = 0, bad = 0;

		for ( var i = 0; i < all.Count; i += step )
		{
			var model = Model.Load( all[i].Path );
			if ( model is null || !model.IsValid() || model.IsError )
			{
				if ( ++bad <= 15 ) Log.Warning( $"tw3_modelsweep: FAIL {all[i].Path}" );
				continue;
			}

			ok++;
		}

		Log.Info( $"tw3_modelsweep[{filter}]: {all.Count} registered, sampled every {step}: ok={ok} failed={bad}" );
	}

	/// <summary>tw3_matinfo - logs the materials of every tw3_model object's model (name, shader, Color/Normal textures).</summary>
	[ConCmd( "tw3_matinfo" )]
	public static void MaterialInfo()
	{
		foreach ( var go in Game.ActiveScene.GetAllObjects( true ).Where( o => o.Name == "tw3_model" ) )
		{
			var renderer = go.Components.Get<ModelRenderer>();
			var model = renderer?.Model;
			if ( model is null ) continue;

			var i = 0;
			foreach ( var m in model.Materials )
			{
				var color = m.GetTexture( "g_tColor" );
				var normal = m.GetTexture( "g_tNormal" );
				Log.Info( $"tw3_matinfo: [{i++}] {m.Name.Split( '/' ).Last()} shader={m.ShaderName} color={(color is null ? "null" : $"{color.Width}x{color.Height} {color.ResourceName}")} normal={(normal is null ? "null" : $"{normal.Width}x{normal.Height} {normal.ResourceName}")}" );
			}
		}
	}

	/// <summary>tw3_matset g_tName [white|black|normal] - sets that texture input on every material of every tw3_model object (to find which unset input draws the error checkerboard).</summary>
	[ConCmd( "tw3_matset" )]
	public static void MaterialSet( string name, string value = "white" )
	{
		var tex = value == "black" ? Texture.Black : Texture.White;
		var n = 0;
		foreach ( var go in Game.ActiveScene.GetAllObjects( true ).Where( o => o.Name == "tw3_model" ) )
		{
			var model = go.Components.Get<ModelRenderer>()?.Model;
			if ( model is null ) continue;
			foreach ( var m in model.Materials ) { m.Set( name, tex ); n++; }
		}

		Log.Info( $"tw3_matset: {name} = {value} on {n} materials" );
	}

	/// <summary>tw3_mattest [texture path] - creates a complex-shader material, sets a texture under several attribute names and reports which read back.</summary>
	[ConCmd( "tw3_mattest" )]
	public static void MaterialTest( string path = "environment/architecture/human/wyzima_castle/textures/wyzima_castle_plaster_white.xbm" )
	{
		var tex = Texture.Load( $"mount://witcher3/{path}.vtex" );
		var mat = Material.Create( "mount://witcher3/tw3_mattest.vmat", "shaders/complex.shader" );
		Log.Info( $"tw3_mattest: tex={(tex is null ? "null" : $"{tex.Width}x{tex.Height}")} mat valid={mat?.IsValid()}" );
		foreach ( var name in new[] { "Color", "g_tColor", "TextureColor", "Albedo", "color", "Normal", "g_tNormal", "TextureNormal" } )
		{
			mat.Set( name, tex );
			var back = mat.GetTexture( name );
			Log.Info( $"tw3_mattest: Set({name}) -> GetTexture {(back is null ? "null" : $"{back.Width}x{back.Height}")}" );
		}
	}

	/// <summary>tw3_shaderdemo [shader] [diffuse] [normal] - spawns a stock box (play mode) with a runtime material on the given shader and two mounted textures.</summary>
	[ConCmd( "tw3_shaderdemo" )]
	public static void ShaderDemo( string shader = "shaders/tw3_standard.shader", string diffuse = "environment/architecture/human/wyzima_castle/textures/wyzima_castle_trim.xbm", string normal = "environment/architecture/human/wyzima_castle/textures/wyzima_castle_trim_n.xbm" )
	{
		var mat = Material.Create( "tw3_shaderdemo", shader );
		var color = Texture.Load( $"mount://witcher3/{diffuse}.vtex" );
		var n = Texture.Load( $"mount://witcher3/{normal}.vtex" );
		mat.Set( "g_tColor", color );
		mat.Set( "g_tNormal", n );
		// Both naming families: the stock shaders take g_tColor / g_tNormal, the generated shaders g_t_Diffuse / g_t_Normal (docs\SHADERGEN_WIRING.md), so the demo renders whatever shader is passed.
		mat.Set( "g_t_Diffuse", color );
		mat.Set( "g_t_Normal", n );
		mat.Set( "g_tAmbientOcclusion", Texture.White );
		Log.Info( $"tw3_shaderdemo: color={color?.Width}x{color?.Height} normal={n?.Width}x{n?.Height}" );

		var go = Game.ActiveScene.CreateObject();
		go.Name = "tw3_shaderdemo";
		go.WorldPosition = new Vector3( 200, 0, 60 );
		go.WorldScale = 2;
		var renderer = go.Components.Create<ModelRenderer>();
		renderer.Model = Model.Load( "models/dev/box.vmdl" );
		renderer.MaterialOverride = mat;
	}
}
