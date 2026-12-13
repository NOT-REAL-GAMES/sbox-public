namespace Sandbox;

using Sandbox.Rendering;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

/// <summary>
/// The scene's static geometry as a <see cref="Bvh"/>, for the global illumination rays the screen can't answer
/// (<c>r.gi.offscreen</c>): rays that leave the view or pass behind something are traced against it instead, and take the
/// sun's and the ambient light off what they hit (split_rc_cs's <c>D_BVH</c>). Mesh components and static model renderers
/// only, each triangle with its material's average colour; rebuilt on a worker when they change.
/// </summary>
sealed class GlobalIlluminationSceneSystem : GameObjectSystem<GlobalIlluminationSceneSystem>
{
	// More than this and the rest is left out: a ray walks the tree without a stack, so a larger scene costs every ray
	const int MaxTriangles = 1_000_000;

	// Updates between looks at whether the static geometry changed
	const int CheckInterval = 60;

	sealed record Built( Bvh Tree, uint[] Colours, int Signature );

	// What's bound, and what was before it: cameras keep the scene's attributes they merged for a frame after they change
	Bvh bound, retired;
	GpuBuffer<uint> colours, retiredColours;

	Task<Built> building;
	int signature;
	bool built, on, warned;
	int sinceCheck = CheckInterval;

	readonly Dictionary<Material, Vector3> albedos = new();

	public GlobalIlluminationSceneSystem( Scene scene ) : base( scene )
	{
		Listen( Stage.FinishUpdate, 0, Update, "UpdateGlobalIlluminationScene" );
	}

	public override void Dispose()
	{
		Scene?.RenderAttributes?.Set( "SplitRcScene", false );
		bound?.Dispose();
		retired?.Dispose();
		colours?.Dispose();
		retiredColours?.Dispose();
		bound = retired = null;
		colours = retiredColours = null;

		base.Dispose();
	}

	void Update()
	{
		if ( !Graphics.IsAvailable || Scene?.RenderAttributes is null )
			return;

		if ( !GlobalIlluminationOptions.Enabled || !GlobalIlluminationOptions.OffScreen )
		{
			// The buffers stay until the system goes, as the DDGI volumes' do: views may still have them bound
			if ( on ) Scene.RenderAttributes.Set( "SplitRcScene", false );
			on = false;
			return;
		}

		if ( building is { IsCompleted: true } )
			Finish();

		if ( building is not null )
			return;

		if ( bound is not null && !on )
		{
			Scene.RenderAttributes.Set( "SplitRcScene", true );
			on = true;
		}

		if ( built && ++sinceCheck < CheckInterval )
			return;

		sinceCheck = 0;

		var meshes = Scene.GetAll<MeshComponent>().Where( x => x.Active && x.Mesh is not null && !x.HideInGame ).ToArray();
		var models = Scene.GetAll<ModelRenderer>().Where( x => x.Active && x.IsBaked ).ToArray();
		var now = Signature( meshes, models );
		if ( built && now == signature )
			return;

		Start( meshes, models, now );
	}

	/// <summary>
	/// What the tree was built from, to see when it needs building again: which renderers, where, and drawn as what. An edit
	/// to a mesh component's faces that leaves these alone isn't seen until something else changes.
	/// </summary>
	static int Signature( MeshComponent[] meshes, ModelRenderer[] models )
	{
		var hash = new HashCode();
		hash.Add( meshes.Length );
		hash.Add( models.Length );

		foreach ( var mesh in meshes )
		{
			hash.Add( mesh.Id );
			hash.Add( mesh.WorldTransform );
			hash.Add( mesh.Color );
		}

		foreach ( var model in models )
		{
			hash.Add( model.Id );
			hash.Add( model.WorldTransform );
			hash.Add( model.Model );
			hash.Add( model.Tint );
			hash.Add( model.BodyGroups );
			hash.Add( model.MaterialOverride );
			hash.Add( model.MaterialGroup );
		}

		return hash.ToHashCode();
	}

	/// <summary>
	/// Read the geometry here, on the main thread, as the lightmap bake does (nothing native is touched off it), then build
	/// the tree on a worker.
	/// </summary>
	void Start( MeshComponent[] meshes, ModelRenderer[] models, int now )
	{
		var vertices = new List<Vector3>();
		var triangleColours = new List<uint>();
		var full = false;

		void Add( Material material, Color tint, Transform transform, ReadOnlySpan<Vector3> points, int[] indices )
		{
			// Glass lets light through
			if ( material?.Flags.IsTranslucent == true )
				return;

			var colour = Pack( Albedo( material ) * (Vector3)tint );
			for ( int i = 0; i + 2 < indices.Length; i += 3 )
			{
				if ( triangleColours.Count >= MaxTriangles )
				{
					full = true;
					return;
				}

				vertices.Add( transform.PointToWorld( points[indices[i]] ) );
				vertices.Add( transform.PointToWorld( points[indices[i + 1]] ) );
				vertices.Add( transform.PointToWorld( points[indices[i + 2]] ) );
				triangleColours.Add( colour );
			}
		}

		foreach ( var mesh in meshes )
		{
			foreach ( var submesh in mesh.Mesh.Triangulate() )
				Add( submesh.Material, mesh.Color, mesh.WorldTransform, Array.ConvertAll( submesh.Vertices, v => v.Position ), submesh.Indices );
		}

		foreach ( var model in models )
		{
			var draws = LightmapGeometry.Read( model.Model, model.BodyGroups, model.LightmapLod );
			if ( draws is null )
				continue;

			var swap = LightmapGeometry.MaterialSwap( model.Model, model.MaterialGroup );
			foreach ( var draw in draws )
				Add( model.MaterialOverride ?? swap( draw.Material ), model.Tint, model.WorldTransform, Array.ConvertAll( draw.Vertices, v => v.Position ), draw.Indices );
		}

		if ( full && !warned )
		{
			Log.Warning( $"Global illumination traces only the first {MaxTriangles:n0} triangles of the scene's static geometry off screen." );
			warned = true;
		}

		built = true;
		signature = now;

		// Nothing to trace: rays that leave the screen stay unanswered
		if ( triangleColours.Count == 0 )
		{
			if ( on ) Scene.RenderAttributes.Set( "SplitRcScene", false );
			on = false;
			return;
		}

		var packed = triangleColours.ToArray();
		building = Task.Run( () => new Built( new Bvh( CollectionsMarshal.AsSpan( vertices ) ), packed, now ) );
	}

	void Finish()
	{
		var task = building;
		building = null;

		if ( !task.IsCompletedSuccessfully )
		{
			Log.Warning( $"Global illumination couldn't build the scene's tree: {task.Exception?.GetBaseException().Message}" );
			return;
		}

		// The one before the last is bound by nothing now
		retired?.Dispose();
		retiredColours?.Dispose();
		retired = bound;
		retiredColours = colours;

		var result = task.Result;
		bound = result.Tree;
		colours = new GpuBuffer<uint>( result.Colours.Length, debugName: "SplitRcTriangleColours" );
		colours.SetData<uint>( result.Colours );

		bound.Bind( Scene.RenderAttributes );
		Scene.RenderAttributes.Set( "SplitRcTriangleColours", colours );
		Scene.RenderAttributes.Set( "SplitRcScene", true );
		on = true;
	}

	Vector3 Albedo( Material material )
	{
		if ( material is null )
			return new Vector3( 0.5f );

		if ( !albedos.TryGetValue( material, out var albedo ) )
			albedos[material] = albedo = BakedLightmap.MaterialColours( material ).Albedo;

		return albedo;
	}

	/// <summary>A triangle's colour as split_rc_cs unpacks it: eight bits each of red, green and blue.</summary>
	static uint Pack( Vector3 colour )
	{
		static uint Channel( float value ) => (uint)(Math.Clamp( value, 0, 1 ) * 255 + 0.5f);
		return Channel( colour.x ) | (Channel( colour.y ) << 8) | (Channel( colour.z ) << 16);
	}
}
