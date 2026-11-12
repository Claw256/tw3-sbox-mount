using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Serves a <c>.w2anims</c> set as clip data (docs\CLIPDATA.md): <c>mount://witcher3/clips/&lt;set path without extension&gt;.clips</c>, a <see cref="ResourceType.Binary"/> resource.
/// The loader returns the file's bytes (<c>byte[]</c>); the decoding is in <see cref="ClipData.Build"/>, run on the first load only.
/// </summary>
class ClipDataLoader( BundleEntry file ) : ResourceLoader<Witcher3Mount>
{
	protected override object Load()
	{
		Witcher3Mount.Trace( "clips", Path );
		var set = W2Anims.Parse( file.Bundle.Read( file ) );
		var path = BundleIndex.NormalizePath( file.Name );
		byte[] Buffer( int n ) => Host.Index.Read( $"{path}.{n}.buffer" );

		// A set that cannot be built (no rig for any of its bone counts, nothing decodes) gives the empty clip file, not an exception: the engine reports a thrown
		// exception as "gave null, expected byte[]". The reason is logged as a warning and the file reads back as zero clips (ClipData.Empty).
		try
		{
			var bytes = ClipData.Build( set, Buffer, frame0 => Host.Rigs.PickForAnimation( frame0 ).Rig, message => Log.Info( $"witcher3: clips {path}: {message}" ) );
			Log.Info( $"witcher3: clips {path}: {bytes.Length} bytes" );
			return bytes;
		}
		catch ( Exception ex )
		{
			Log.Warning( $"witcher3: clips {path}: no clip data ({ex.Message}); served as an empty clip set" );
			return ClipData.Empty();
		}
	}

	/// <summary>Registers one clip resource per <c>.w2anims</c> of the index. Developer-only: they are loaded by path, not listed in the Asset Browser.</summary>
	public static void Register( MountContext context, BundleIndex index )
	{
		const string Extension = ".w2anims";
		var count = 0;
		foreach ( var (path, entry) in index.Files )
		{
			if ( !path.EndsWith( Extension, StringComparison.OrdinalIgnoreCase ) )
				continue;

			var stem = path[..^Extension.Length];
			context.Add( ResourceType.Binary, $"clips/{stem}.clips", new ClipDataLoader( entry ) { Flags = ResourceFlags.DeveloperOnly } );
			count++;
		}

		Log.Info( $"Registered {count} .w2anims clip sets (binary, mount://witcher3/clips/...)" );
	}
}
