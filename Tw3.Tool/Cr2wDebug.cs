using Tw3.Archive;
using Tw3.CR2W;

/// <summary>Inspection helpers for CR2W resources: listing, chunk/property dumps.</summary>
static class Cr2wDebug
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool ls <substring> [maxCount] - lists bundle paths (with sizes) containing the substring
	public static int List( string filter, int max )
	{
		using var index = BundleIndex.Open( Bundles );
		var n = 0;
		foreach ( var (path, e) in index.Files.OrderBy( f => f.Value.Size ) )
		{
			if ( !path.Contains( filter, StringComparison.OrdinalIgnoreCase ) ) continue;
			Console.WriteLine( $"{e.Size,9}  {path}" );
			if ( ++n >= max ) break;
		}
		return 0;
	}

	static void Print( Cr2wValue v, string indent )
	{
		switch ( v )
		{
			case Cr2wStruct s:
				foreach ( var f in s.Fields )
				{
					if ( f.Value is Cr2wStruct or Cr2wArray )
					{
						Console.WriteLine( $"{indent}{f.Name} : {f.TypeName}" );
						Print( f.Value, indent + "  " );
					}
					else
						Console.WriteLine( $"{indent}{f.Name} : {f.TypeName} = {Show( f.Value )}" );
				}
				break;
			case Cr2wArray a:
				for ( var i = 0; i < a.Items.Count && i < 6; i++ )
				{
					if ( a.Items[i] is Cr2wScalar or Cr2wRaw ) Console.WriteLine( $"{indent}[{i}] {Show( a.Items[i] )}" );
					else { Console.WriteLine( $"{indent}[{i}]" ); Print( a.Items[i], indent + "  " ); }
				}
				if ( a.ElementType == "Uint8" && a.Items.Count <= 256 ) Console.WriteLine( $"{indent}bytes: " + string.Join( " ", a.Items.Select( x => ((Cr2wScalar)x).Integer.ToString( "X2" ) ) ) );
				if ( a.Items.Count > 6 ) Console.WriteLine( $"{indent}... {a.Items.Count} items" );
				break;
		}
	}

	static string Show( Cr2wValue v ) => v switch
	{
		Cr2wScalar s => s.Text ?? (s.Real != 0 && s.Integer == 0 ? s.Real.ToString( "G9" ) : s.Integer.ToString()),
		Cr2wRaw r => $"RAW[{r.Bytes.Length}] " + string.Join( " ", r.Bytes.Take( 32 ).Select( b => $"{b:X2}" ) ),
		_ => v.ToString() ?? "",
	};

	// Tw3.Tool cr2w-dump <path> - header counts, chunk list and each chunk's typed property tree
	public static int Dump( string path )
	{
		using var index = BundleIndex.Open( Bundles );
		var data = System.IO.File.Exists( path ) ? System.IO.File.ReadAllBytes( path ) : index.Read( path );
		var f = Cr2wFile.Parse( data );
		Console.WriteLine( $"{path}: {data.Length} bytes, version {f.Version}, {f.Names.Count} names, {f.Chunks.Count} chunks" );
		for ( var i = 0; i < f.Imports.Count; i++ ) Console.WriteLine( $"  import {i + 1}: {f.Imports[i].ClassName} {f.Imports[i].Path} flags={f.Imports[i].Flags}" );
		foreach ( var b in f.Buffers ) Console.WriteLine( $"  buffer: {b}" );
		for ( var i = 0; i < f.Chunks.Count; i++ )
		{
			var c = f.Chunks[i];
			Console.WriteLine( $"[{i}] {c.TypeName} flags={c.Flags:X} parent={c.ParentId} off={c.DataOffset} size={c.DataSize}" );
			try
			{
				var tree = Cr2wReader.ReadChunk( f, c, out var end );
				Print( tree, "    " );
				var left = c.DataOffset + c.DataSize - end;
				Console.WriteLine( $"    -- trailer: {left} bytes: " + string.Join( " ", data.Skip( end ).Take( Math.Min( 32, left ) ).Select( b => $"{b:X2}" ) ) );
			}
			catch ( Exception ex ) { Console.WriteLine( $"    ERR {ex.Message}" ); }
		}
		return 0;
	}
}

/// <summary>Scratch investigation of SMeshCookedData.renderChunks (to be replaced by W2Mesh once the layout is verified).</summary>
static class RenderChunkDebug
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool rc-dump <path> [rowSize] [rows]
	public static int Run( string path, int row, int rows )
	{
		using var index = BundleIndex.Open( Bundles );
		var data = index.Read( path );
		var f = Cr2wFile.Parse( data );
		var mesh = Cr2wReader.ReadChunk( f, f.Chunks[0], out _ );
		var cooked = mesh.Get<Cr2wStruct>( "cookedData" )!;
		var rc = cooked.Get<Cr2wArray>( "renderChunks" )!.Items.Select( x => (byte)((Cr2wScalar)x).Integer ).ToArray();
		var chunks = mesh.Get<Cr2wArray>( "chunks" )!;
		Console.WriteLine( $"renderChunks {rc.Length} bytes, chunks {chunks.Items.Count}" );
		for ( var i = 0; i < chunks.Items.Count && i < rows; i++ )
		{
			var s = (Cr2wStruct)chunks.Items[i];
			Console.WriteLine( $"chunk {i}: " + string.Join( " ", s.Fields.Select( x => $"{x.Name}={((Cr2wScalar)x.Value).Integer}" ) ) );
		}
		Console.WriteLine( $"head byte: {rc[0]}" );
		for ( var i = 1; i + row <= rc.Length && i / row < rows; i += row )
			Console.WriteLine( $"{i,5}: " + string.Join( " ", rc.Skip( i ).Take( row ).Select( b => $"{b:X2}" ) ) );
		return 0;
	}
}

static class RenderChunkDebug2
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool rc-table <path>: decodes renderChunks with the hypothesised 37-byte entry
	public static int Run( string path )
	{
		using var index = BundleIndex.Open( Bundles );
		var data = index.Read( path );
		var f = Cr2wFile.Parse( data );
		var mesh = Cr2wReader.ReadChunk( f, f.Chunks[0], out _ );
		var cooked = mesh.Get<Cr2wStruct>( "cookedData" )!;
		var rc = cooked.Get<Cr2wArray>( "renderChunks" )!.Items.Select( x => (byte)((Cr2wScalar)x).Integer ).ToArray();
		var lods = cooked.Get<Cr2wArray>( "renderLODs" )!.Items.Select( x => ((Cr2wScalar)x).Real ).ToArray();
		var chunks = mesh.Get<Cr2wArray>( "chunks" )!.Items.Cast<Cr2wStruct>().ToList();
		Console.WriteLine( $"lods [{string.Join( ",", lods )}] head={rc[0]} chunks={chunks.Count} len={rc.Length}" );
		var n = rc[0];
		for ( var i = 0; i < n; i++ )
		{
			var e = rc.AsSpan( 1 + i * 37, 37 ).ToArray();
			uint U32( int o ) => BitConverter.ToUInt32( e, o );
			Console.WriteLine( $"{i,3}: b0={e[0]:X2} b1={e[1]:X2} off=[{U32( 2 )},{U32( 6 )},{U32( 10 )}] z={U32( 14 )},{U32( 18 )} b22={e[22]:X2} idxOff={U32( 23 )} b27={e[27]:X2} nv={BitConverter.ToUInt16( e, 28 )} ni={U32( 30 )} mat={e[34]} tail={e[35]:X2}{e[36]:X2}" );
		}
		return 0;
	}
}

static class MatDebug
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool mat-dump <path> - parameters of every CMaterialInstance chunk
	public static int Run( string path )
	{
		using var index = BundleIndex.Open( Bundles );
		var f = Cr2wFile.Parse( index.Read( path ) );
		for ( var i = 0; i < f.Chunks.Count; i++ )
		{
			if ( f.Chunks[i].TypeName != "CMaterialInstance" ) continue;
			var tree = Cr2wReader.ReadChunk( f, f.Chunks[i], out var end );
			Console.WriteLine( $"[{i}] props: " + string.Join( ", ", tree.Fields.Select( x => $"{x.Name}:{x.TypeName}" ) ) );
			foreach ( var p in f.ReadParameters( f.Chunks[i], end ) )
			{
				var v = p.Value switch
				{
					Cr2wScalar { } s when p.TypeName.StartsWith( "handle:" ) => s.Integer < 0 ? f.Imports[(int)-s.Integer - 1].Path : $"chunk {s.Integer - 1}",
					Cr2wScalar s => s.Real != 0 ? s.Real.ToString( "G6" ) : s.Integer.ToString(),
					Cr2wStruct st => string.Join( " ", st.Fields.Select( q => $"{q.Name}={(q.Value is Cr2wScalar c ? c.Real.ToString( "G4" ) : "?")}" ) ),
					Cr2wRaw r => "RAW " + string.Join( " ", r.Bytes.Take( 16 ).Select( b => $"{b:X2}" ) ),
					_ => p.Value.ToString() ?? "",
				};
				Console.WriteLine( $"    {p.Name} : {p.TypeName} = {v}" );
			}
		}
		return 0;
	}
}
