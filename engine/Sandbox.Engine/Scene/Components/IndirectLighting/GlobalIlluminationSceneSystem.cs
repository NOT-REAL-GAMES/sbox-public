namespace Sandbox;

using Borealis;
using Sandbox.Rendering;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Supplies scene geometry for Split Radiance Cascades. Hardware ray queries use rigid renderers and mesh components.
/// The optional software BVH continues screen-space rays through static geometry.
/// </summary>
sealed class GlobalIlluminationSceneSystem : GameObjectSystem<GlobalIlluminationSceneSystem>
{
	const int MaxTriangles = 1_000_000;
	const int CheckInterval = 60;

	enum TraceMode { None, Hardware, Software }

	/// <summary>
	/// What a ray that hits a triangle sees of it: its albedo, eight bits each of red, green and blue, and the light it gives
	/// off, red, green and blue in nine bits each under a shared five bit exponent (RGB9E5), as split_rc_cs reads them.
	/// </summary>
	[StructLayout( LayoutKind.Sequential )]
	internal readonly record struct TraceSurface( uint Albedo, uint Emission );

	sealed class Geometry : IDisposable
	{
		public Bvh Software;
		public GpuRayTracingScene Hardware;
		public GpuBuffer<TraceSurface> Colours;
		public GpuBuffer<Vector4> Normals;

		public void Dispose()
		{
			Software?.Dispose();
			Hardware?.Dispose();
			Colours?.Dispose();
			Normals?.Dispose();
		}
	}

	sealed record SoftwareBuild( Task<Bvh> Tree, TraceSurface[] Colours );

	Geometry bound, retired;
	SoftwareBuild building;
	TraceMode mode;
	int? signature;
	int sinceCheck;
	bool warnedForTriangleLimit, hardwareFailed;
	Dictionary<Guid, Transform> rigidTransforms = new();

	public GlobalIlluminationSceneSystem( Scene scene ) : base( scene )
	{
		Listen( Stage.FinishUpdate, 0, Update, "UpdateGlobalIlluminationScene" );
	}

	public override void Dispose()
	{
		Publish( null );
		retired?.Dispose();
		retired = null;
		AbandonSoftwareBuild();
		base.Dispose();
	}

	void Update()
	{
		if ( !Graphics.IsAvailable || Scene?.RenderAttributes is null ) return;

		var enabled = GlobalIlluminationOptions.IsEnabled;
		var useHardware = enabled && GlobalIlluminationOptions.UseRayTracing;
		if ( !useHardware ) hardwareFailed = false;
		var wanted = TraceMode.None;
		if ( enabled )
		{
			if ( useHardware && !hardwareFailed ) wanted = TraceMode.Hardware;
			else if ( GlobalIlluminationOptions.OffScreen ) wanted = TraceMode.Software;
		}

		if ( wanted != mode )
		{
			Publish( null );
			AbandonSoftwareBuild();
			rigidTransforms.Clear();
			signature = null;
			mode = wanted;
		}

		if ( mode == TraceMode.None ) return;
		if ( building is { Tree.IsCompleted: false } ) return;
		if ( building is null && signature.HasValue && ++sinceCheck < CheckInterval ) return;

		sinceCheck = 0;
		var meshes = Scene.GetAll<MeshComponent>().Where( x => x.Active && x.Mesh is not null && !x.HideInGame ).ToArray();
		var models = CollectModels();
		var now = Signature( meshes, models );
		if ( signature == now )
		{
			if ( building is not null ) FinishSoftwareBuild();
			return;
		}

		AbandonSoftwareBuild();
		signature = now;
		Build( meshes, models );
	}

	List<ModelRenderer> CollectModels()
	{
		var models = new List<ModelRenderer>();
		var transforms = mode == TraceMode.Hardware ? new Dictionary<Guid, Transform>() : null;
		foreach ( var model in Scene.GetAll<ModelRenderer>() )
		{
			if ( !model.Active ) continue;
			if ( mode == TraceMode.Software )
			{
				if ( model.IsBaked ) models.Add( model );
				continue;
			}

			if ( !model.HasRigidRenderMeshes || !model.RenderOptions.Game || model.RenderOptions.Overlay
				|| model.RenderType == ModelRenderer.ShadowRenderType.ShadowsOnly || model.GameObject.Tags.Has( "hidden", false ) ) continue;
			if ( !model.GameObject.IsStatic )
			{
				var transform = model.WorldTransform;
				transforms[model.Id] = transform;
				// Leave moving rigid objects to screen-space GI until they settle. Otherwise a single actor's motion
				// would continuously rebuild the entire world-space acceleration structure.
				if ( rigidTransforms.TryGetValue( model.Id, out var previous ) && !previous.Equals( transform ) ) continue;
			}
			models.Add( model );
		}

		if ( transforms is not null ) rigidTransforms = transforms;
		return models;
	}

	static int Signature( MeshComponent[] meshes, List<ModelRenderer> models )
	{
		var hash = new HashCode();
		hash.Add( meshes.Length );
		hash.Add( models.Count );

		foreach ( var mesh in meshes )
		{
			hash.Add( mesh.Id );
			hash.Add( mesh.Mesh );
			hash.Add( mesh.Mesh.TopologyVersion );
			hash.Add( mesh.WorldTransform );
			hash.Add( mesh.Color );
		}

		foreach ( var model in models )
		{
			hash.Add( model.Id );
			hash.Add( model.WorldTransform );
			hash.Add( model.Model );
			hash.Add( model.Model.MeshInfo );
			hash.Add( model.Tint );
			hash.Add( model.BodyGroups );
			hash.Add( model.LightmapLod );
			hash.Add( model.MaterialOverride );
			hash.Add( model.MaterialGroup );
			hash.Add( model.MaterialOverrideVersion );
			var materials = model.Model.Materials;
			for ( int i = 0; i < materials.Length; i++ )
			{
				var material = model.MaterialOverride ?? model.Materials.GetOverride( i ) ?? materials[i];
				hash.Add( material?.ShaderVersion );
				hash.Add( material?.SetInCodeVersion );
			}
		}

		return hash.ToHashCode();
	}

	/// <summary>Read model meshes on the main thread and put one surface and geometric normal at each triangle index.</summary>
	void Build( MeshComponent[] meshes, List<ModelRenderer> models )
	{
		var vertices = new List<Vector3>();
		var colours = new List<TraceSurface>();
		var normals = mode == TraceMode.Hardware ? new List<Vector4>() : null;
		var surfaces = new Dictionary<Material, (Vector3 Albedo, Vector3 Emission)>();
		var full = false;

		void Add( Material material, Color tint, Transform transform, ReadOnlySpan<Vector3> points, int[] indices )
		{
			if ( full || material?.Flags.IsTranslucent == true ) return;

			var surface = (Albedo: new Vector3( 0.5f ), Emission: Vector3.Zero);
			if ( material is not null && !surfaces.TryGetValue( material, out surface ) )
				surfaces[material] = surface = BakedLightmap.MaterialColours( material );
			var colour = new TraceSurface( Pack( surface.Albedo * (Vector3)tint ), PackHdr( surface.Emission * (Vector3)tint ) );
			for ( int i = 0; i + 2 < indices.Length; i += 3 )
			{
				if ( colours.Count == MaxTriangles )
				{
					full = true;
					return;
				}

				var a = transform.PointToWorld( points[indices[i]] );
				var b = transform.PointToWorld( points[indices[i + 1]] );
				var c = transform.PointToWorld( points[indices[i + 2]] );
				vertices.Add( a );
				vertices.Add( b );
				vertices.Add( c );
				colours.Add( colour );
				normals?.Add( new Vector4( Vector3.Cross( b - a, c - a ).Normal, 0 ) );
			}
		}

		foreach ( var mesh in meshes )
		{
			foreach ( var submesh in mesh.Mesh.Triangulate() )
				Add( submesh.Material, mesh.Color, mesh.WorldTransform, Array.ConvertAll( submesh.Vertices, v => v.Position ), submesh.Indices );
			if ( full ) break;
		}

		foreach ( var model in models )
		{
			if ( full ) break;
			var draws = LightmapGeometry.Read( model.Model, model.BodyGroups, model.LightmapLod );
			if ( draws is null ) continue;

			var materials = model.Model.Materials;
			var swap = LightmapGeometry.MaterialSwap( model.Model, model.MaterialGroup );
			foreach ( var draw in draws )
			{
				var slot = materials.IndexOf( draw.Material );
				var material = model.MaterialOverride ?? (slot >= 0 ? model.Materials.GetOverride( slot ) : null) ?? swap( draw.Material );
				Add( material, model.Tint, model.WorldTransform, Array.ConvertAll( draw.Vertices, v => v.Position ), draw.Indices );
			}
		}

		if ( full && !warnedForTriangleLimit )
		{
			Log.Warning( $"Global illumination traces only the first {MaxTriangles:n0} triangles of the scene geometry." );
			warnedForTriangleLimit = true;
		}

		if ( colours.Count == 0 ) Publish( null );
		else if ( normals is not null ) BuildHardware( vertices, colours, normals );
		else building = new SoftwareBuild( Task.Run( () => new Bvh( CollectionsMarshal.AsSpan( vertices ) ) ), colours.ToArray() );
	}

	void BuildHardware( List<Vector3> positions, List<TraceSurface> colours, List<Vector4> normals )
	{
		var result = new Geometry();
		try
		{
			result.Hardware = RenderHost.Current.Device.CreateRayTracingScene( CollectionsMarshal.AsSpan( positions ) );
			result.Colours = new GpuBuffer<TraceSurface>( colours.Count, debugName: "SplitRcRayTracingColors" );
			result.Colours.SetData( CollectionsMarshal.AsSpan( colours ) );
			result.Normals = new GpuBuffer<Vector4>( normals.Count, debugName: "SplitRcRayTracingNormals" );
			result.Normals.SetData( CollectionsMarshal.AsSpan( normals ) );
		}
		catch ( Exception ex )
		{
			result.Dispose();
			Publish( null );
			hardwareFailed = true;
			Log.Warning( $"Global illumination couldn't prepare hardware ray queries: {ex.Message}" );
			return;
		}
		Publish( result );
	}

	void FinishSoftwareBuild()
	{
		var completed = building;
		building = null;
		if ( !completed.Tree.IsCompletedSuccessfully )
		{
			Publish( null );
			Log.Warning( $"Global illumination couldn't build the scene's software BVH: {completed.Tree.Exception?.GetBaseException().Message}" );
			return;
		}

		var result = new Geometry { Software = completed.Tree.Result };
		try
		{
			result.Colours = new GpuBuffer<TraceSurface>( completed.Colours.Length, debugName: "SplitRcTriangleColours" );
			result.Colours.SetData( completed.Colours.AsSpan() );
			result.Software.Bind( Scene.RenderAttributes );
		}
		catch ( Exception ex )
		{
			result.Dispose();
			Publish( null );
			Log.Warning( $"Global illumination couldn't upload the scene's software BVH: {ex.Message}" );
			return;
		}
		Publish( result );
	}

	void AbandonSoftwareBuild()
	{
		if ( building is null ) return;
		_ = building.Tree.ContinueWith( task =>
		{
			if ( task.IsCompletedSuccessfully ) task.Result.Dispose();
			else _ = task.Exception;
		}, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default );
		building = null;
	}

	void Publish( Geometry result )
	{
		var attributes = Scene?.RenderAttributes;
		attributes?.Set( "SplitRcScene", result?.Software is not null );
		attributes?.Set( "SplitRcRayTracingSceneEnabled", result?.Hardware is not null );
		if ( attributes?.ManagedValues is { } managed )
		{
			managed.SetObject( "SplitRcTriangleColours", result?.Software is not null ? result.Colours : null );
			if ( result?.Software is null )
			{
				managed.SetObject( "BvhNodes", null );
				managed.SetObject( "BvhTriangles", null );
			}
			managed.SetObject( "SplitRcRayTracingScene", result?.Hardware );
			managed.SetObject( "SplitRcRayTracingColors", result?.Hardware is not null ? result.Colours : null );
			managed.SetObject( "SplitRcRayTracingNormals", result?.Normals );
		}

		// A rendered view may still hold copies of the old attributes while this update publishes the next set.
		if ( bound is not null )
		{
			retired?.Dispose();
			retired = bound;
		}
		bound = result;
	}

	static uint Pack( Vector3 colour )
	{
		static uint Channel( float value ) => (uint)(Math.Clamp( value, 0, 1 ) * 255 + 0.5f);
		return Channel( colour.x ) | (Channel( colour.y ) << 8) | (Channel( colour.z ) << 16);
	}

	/// <summary>
	/// Light of any brightness in 32 bits (RGB9E5): nine bits each of red, green and blue under a shared exponent, up to about
	/// 65000, which split_rc_cs's RcUnpackHdr reads back.
	/// </summary>
	internal static uint PackHdr( Vector3 colour )
	{
		const int Bias = 15, Bits = 9;
		const float Max = 511.0f / 512.0f * 65536.0f;
		float r = Math.Clamp( colour.x, 0, Max ), g = Math.Clamp( colour.y, 0, Max ), b = Math.Clamp( colour.z, 0, Max );
		var largest = MathF.Max( r, MathF.Max( g, b ) );
		if ( !(largest > 0) ) return 0;

		var exponent = Math.Max( -Bias - 1, (int)MathF.Floor( MathF.Log2( largest ) ) ) + 1 + Bias;
		var step = MathF.Pow( 2, exponent - Bias - Bits );
		if ( (int)MathF.Floor( largest / step + 0.5f ) == 1 << Bits )
		{
			step *= 2;
			exponent++;
		}

		uint Channel( float value ) => (uint)Math.Min( (int)MathF.Floor( value / step + 0.5f ), (1 << Bits) - 1 );
		return Channel( r ) | (Channel( g ) << 9) | (Channel( b ) << 18) | ((uint)exponent << 27);
	}
}
