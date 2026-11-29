using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Extracted physical surface material catalog from <c>collision.cache</c>:
/// all distinct physical material tags (57 in the base install) plus the mesh-to-dominant-surface map
/// across all <see cref="CollisionKind.Mesh"/> (<c>.w2mesh</c>) entries.
/// </summary>
public sealed record SurfaceExport(
	int MaterialCount,
	IReadOnlyList<string> Materials,
	int TotalMeshEntries,
	int MappedMeshCount,
	IReadOnlyDictionary<string, int> SurfaceCounts,
	IReadOnlyDictionary<string, string> MeshSurfaces );

/// <summary>
/// Lazily extracts physical surface material tags from <c>collision.cache</c> and exposes them at
/// <c>mount://witcher3/data/collision/surfaces.json</c>.
/// </summary>
public static class SurfaceLoader
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );
	static readonly object Lock = new();

	static Witcher3Mount? _mount;
	static SurfaceExport? _cached;

	/// <summary>
	/// Registers the lazy <c>mount://witcher3/data/collision/surfaces.json</c> resource.
	/// Does not open or scan <c>collision.cache</c> until first access.
	/// </summary>
	public static void Register( MountContext context, Witcher3Mount mount )
	{
		lock ( Lock )
		{
			_mount = mount;
			_cached = null;
		}

		context.Add( ResourceType.Text, "data/collision/surfaces.json", new DataJsonLoader( BuildSurfacesJson ) { Flags = ResourceFlags.DeveloperOnly } );
		Log.Info( "Registered collision surface tags (lazy): mount://witcher3/data/collision/surfaces.json" );
	}

	/// <summary>Clears cached surface data and mount reference on mount shutdown.</summary>
	public static void Shutdown()
	{
		lock ( Lock )
		{
			_cached = null;
			_mount = null;
		}
	}

	/// <summary>Lazily scans <c>collision.cache</c> and returns the cached <see cref="SurfaceExport"/>.</summary>
	public static SurfaceExport EnsureLoaded()
	{
		lock ( Lock )
		{
			if ( _cached is not null )
				return _cached;

			var mount = _mount ?? throw new InvalidOperationException( "SurfaceLoader is not registered" );
			var cache = mount.Collisions ?? throw new InvalidOperationException( "collision.cache is not available" );

			var export = BuildExport( cache );
			_cached = export;

			Log.Info( $"Extracted collision surface tags: {export.MaterialCount} materials, {export.MappedMeshCount}/{export.TotalMeshEntries} .w2mesh entries mapped" );
			return export;
		}
	}

	/// <summary>Returns the dominant physical surface material for a <c>.w2mesh</c> depot path, or null if unknown.</summary>
	public static string? GetMeshSurface( string depotPath )
	{
		var export = EnsureLoaded();
		var normalized = BundleIndex.NormalizePath( depotPath );
		return export.MeshSurfaces.TryGetValue( normalized, out var surface ) ? surface : null;
	}

	/// <summary>Builds a <see cref="SurfaceExport"/> from an open <see cref="CollisionCache"/> (deduplicating shared zlib payloads by offset).</summary>
	public static SurfaceExport BuildExport( CollisionCache cache )
	{
		var allMaterials = new HashSet<string>( StringComparer.Ordinal );
		var meshSurfaces = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		var surfaceCounts = new Dictionary<string, int>( StringComparer.Ordinal );
		var payloadCache = new Dictionary<long, (IReadOnlyList<string> Materials, string? Dominant)>();
		var totalMeshEntries = 0;

		foreach ( var entry in cache.Entries )
		{
			if ( !payloadCache.TryGetValue( entry.Offset, out var info ) )
			{
				try
				{
					var cooked = CookedCollision.Parse( cache.Read( entry ) );
					info = (cooked.GetSurfaceMaterials(), entry.Kind == CollisionKind.Mesh ? cooked.GetDominantSurfaceMaterial() : null);
				}
				catch ( Exception ex )
				{
					Log.Warning( $"witcher3: collision.cache surface scan '{entry.Name}': {ex.Message}" );
					info = (Array.Empty<string>(), null);
				}

				payloadCache[entry.Offset] = info;
			}
			else if ( entry.Kind == CollisionKind.Mesh && info.Dominant is null && info.Materials.Count > 0 )
			{
				// Shared payload was first encountered on a non-Mesh entry; compute dominant surface for Mesh entries.
				try
				{
					var cooked = CookedCollision.Parse( cache.Read( entry ) );
					info = (info.Materials, cooked.GetDominantSurfaceMaterial());
					payloadCache[entry.Offset] = info;
				}
				catch ( Exception )
				{
					// Keep previous info on error.
				}
			}

			foreach ( var mat in info.Materials )
				allMaterials.Add( mat );

			if ( entry.Kind == CollisionKind.Mesh )
			{
				totalMeshEntries++;
				if ( info.Dominant is not null )
				{
					var normalized = BundleIndex.NormalizePath( entry.Name );
					if ( meshSurfaces.TryAdd( normalized, info.Dominant ) )
						surfaceCounts[info.Dominant] = surfaceCounts.GetValueOrDefault( info.Dominant ) + 1;
				}
			}
		}

		var sortedMaterials = allMaterials.OrderBy( static m => m, StringComparer.Ordinal ).ToArray();
		var orderedCounts = surfaceCounts
			.OrderByDescending( static kv => kv.Value )
			.ThenBy( static kv => kv.Key, StringComparer.Ordinal )
			.ToDictionary( static kv => kv.Key, static kv => kv.Value, StringComparer.Ordinal );

		return new SurfaceExport(
			sortedMaterials.Length,
			sortedMaterials,
			totalMeshEntries,
			meshSurfaces.Count,
			orderedCounts,
			meshSurfaces );
	}

	static string BuildSurfacesJson()
	{
		Witcher3Mount.Trace( "data", "data/collision/surfaces.json" );
		return DataSerializers.Json( EnsureLoaded() );
	}

	/// <summary>Console command that scans <c>collision.cache</c> surface tags and logs totals plus sample mesh surfaces.</summary>
	[ConCmd( "witcher3_surfaces_test", Help = "Scan collision.cache physical surface tags and log total surface types, mapped meshes, and sample mesh surfaces. Optional arg: substring filter." )]
	public static void SurfacesTestCommand( string? filter = null )
	{
		SurfaceExport export;
		try
		{
			export = EnsureLoaded();
		}
		catch ( Exception ex )
		{
			Log.Warning( $"[witcher3_surfaces_test] Failed to load collision surfaces: {ex.Message}" );
			return;
		}

		Log.Info(
			$"[witcher3_surfaces_test] SurfaceTypes={export.MaterialCount}, TotalMeshEntries={export.TotalMeshEntries}, " +
			$"MappedMeshes={export.MappedMeshCount}, Unmapped={export.TotalMeshEntries - export.MappedMeshCount}" );

		var top = export.SurfaceCounts.Take( 12 ).Select( static kv => $"{kv.Key}={kv.Value}" );
		Log.Info( $"[witcher3_surfaces_test] Top surfaces: {string.Join( ", ", top )}" );

		var samples = string.IsNullOrWhiteSpace( filter )
			? export.MeshSurfaces.Take( 10 )
			: export.MeshSurfaces.Where( kv =>
				kv.Key.Contains( filter, StringComparison.OrdinalIgnoreCase ) ||
				kv.Value.Contains( filter, StringComparison.OrdinalIgnoreCase ) ).Take( 15 );

		Log.Info( "[witcher3_surfaces_test] Sample mesh surfaces:" );
		foreach ( var (mesh, surface) in samples )
			Log.Info( $"  {surface,-18} <- {mesh}" );
	}
}
