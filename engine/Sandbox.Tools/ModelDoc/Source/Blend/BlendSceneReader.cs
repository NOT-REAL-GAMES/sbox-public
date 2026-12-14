using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Sandbox.ModelDoc.Source.Blend;

using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

/// <summary>
/// Reads a Blender file's meshes, armatures, shape keys, materials and actions without Blender. What is read is what
/// is saved: modifiers other than Armature, Mirror and Smooth by Angle aren't applied, and a pose comes from an
/// action's keyframes alone (no constraints, drivers or IK).
/// </summary>
internal sealed partial class BlendSceneReader
{
	private const int ObjectMesh = 1;
	private const int ObjectArmature = 25;

	private readonly BlendFile _file;
	private readonly string _path;
	private readonly BlendScene _scene = new();
	private readonly Dictionary<int, Matrix4x4> _worlds = new();
	private readonly Dictionary<(int Armature, string Bone), int> _boneIndices = new();
	private readonly Dictionary<int, BlendRef> _objects = new();

	private BlendSceneReader( BlendFile file, string path )
	{
		_file = file;
		_path = path;
	}

	/// <param name="data">The file's bytes.</param>
	/// <param name="path">Where the file is, to find the images it names relative to itself. May be null.</param>
	public static BlendScene Read( byte[] data, string path = null )
	{
		var reader = new BlendSceneReader( BlendFile.Read( data ), path );
		reader.ReadScene();
		return reader._scene;
	}

	private void ReadScene()
	{
		_scene.BlenderVersion = _file.Version;

		var scene = _file.Datablocks( "GLOB" ).FirstOrDefault().Ref( "curscene" );
		if ( scene.IsNull )
			scene = _file.Datablocks( "SC" ).FirstOrDefault();

		if ( scene.IsValid )
		{
			var rate = scene.Float( "r.frs_sec", 24 );
			var rateBase = scene.Float( "r.frs_sec_base", 1 );
			_scene.FrameRate = rate > 0 && rateBase > 0 ? rate / rateBase : 24;

			var unit = scene.Float( "unit.scale_length", 1 );
			_scene.UnitScale = unit > 0 ? unit : 1;
		}

		foreach ( var item in SceneObjects( scene ) )
			_objects.TryAdd( item.Offset, item );

		// Meshes drawn in place of bones aren't part of the model
		var boneShapes = new HashSet<int>();
		foreach ( var item in _file.Datablocks( "OB" ) )
		{
			foreach ( var channel in item.Ref( "pose" ).List( "chanbase" ) )
			{
				if ( channel.Target( "custom" ) is { } shape )
					boneShapes.Add( shape.Offset );
			}
		}

		foreach ( var item in _objects.Values.Where( x => x.Int( "type" ) == ObjectArmature ) )
			ReadArmature( item );

		foreach ( var item in _objects.Values.Where( x => x.Int( "type" ) == ObjectMesh ) )
		{
			// The camera icon: not part of what the file renders
			var hidden = (item.Int( item.FirstField( "visibility_flag", "restrictflag" ) ?? "restrictflag" ) & 4) != 0;
			if ( hidden || boneShapes.Contains( item.Offset ) )
				continue;

			try
			{
				ReadMeshObject( item );
			}
			catch ( Exception e ) when ( e is InvalidDataException or IndexOutOfRangeException or ArgumentException )
			{
				_scene.Warnings.Add( $"Mesh '{item.IdName}' couldn't be read: {e.Message}" );
			}
		}

		ReadActions();
	}

	private IEnumerable<BlendRef> SceneObjects( BlendRef scene )
	{
		var found = new List<BlendRef>();
		if ( scene.IsValid )
		{
			var visited = new HashSet<int>();
			void Collect( BlendRef collection )
			{
				if ( collection.IsNull || !visited.Add( collection.Offset ) )
					return;

				foreach ( var entry in collection.List( "gobject" ) )
				{
					if ( entry.Ref( "ob" ) is { IsValid: true } item )
						found.Add( item );
				}

				foreach ( var child in collection.List( "children" ) )
					Collect( child.Ref( "collection" ) );
			}

			Collect( scene.Ref( "master_collection" ) );

			// Before 2.8 a scene listed its objects itself
			foreach ( var entry in scene.List( "base" ) )
			{
				if ( entry.Ref( "object" ) is { IsValid: true } item )
					found.Add( item );
			}
		}

		return found.Count > 0 ? found : _file.Datablocks( "OB" ).ToList();
	}

	// ------------------------------------------------------------------ transforms

	internal static Matrix4x4 Matrix( float[] m ) => m.Length < 16
		? Matrix4x4.Identity
		: new Matrix4x4( m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15] );

	internal static Vector3 Vector( float[] v, float fallback = 0 ) =>
		v.Length < 3 ? new Vector3( fallback ) : new Vector3( v[0], v[1], v[2] );

	/// <summary>Blender keeps quaternions W first.</summary>
	internal static Quaternion Quat( float[] q ) =>
		q.Length < 4 || (q[0] == 0 && q[1] == 0 && q[2] == 0 && q[3] == 0) ? Quaternion.Identity : Quaternion.Normalize( new Quaternion( q[1], q[2], q[3], q[0] ) );

	/// <summary>A rotation in one of Blender's modes: 0 quaternion, 1 to 6 Euler XYZ, XZY, YXZ, YZX, ZXY, ZYX, -1 axis and angle.</summary>
	internal static Matrix4x4 Rotation( int mode, Vector3 euler, Quaternion quaternion, Vector3 axis, float angle )
	{
		if ( mode == 0 )
			return Matrix4x4.CreateFromQuaternion( quaternion );

		if ( mode < 0 )
			return axis.LengthSquared() > 1e-12f ? Matrix4x4.CreateFromAxisAngle( Vector3.Normalize( axis ), angle ) : Matrix4x4.Identity;

		// The axes turn in the order the mode names them
		var x = Matrix4x4.CreateRotationX( euler.X );
		var y = Matrix4x4.CreateRotationY( euler.Y );
		var z = Matrix4x4.CreateRotationZ( euler.Z );
		return mode switch
		{
			2 => x * z * y,
			3 => y * x * z,
			4 => y * z * x,
			5 => z * x * y,
			6 => z * y * x,
			_ => x * y * z,
		};
	}

	private Matrix4x4 ObjectWorld( BlendRef item, int depth = 0 )
	{
		if ( item.IsNull )
			return Matrix4x4.Identity;

		if ( _worlds.TryGetValue( item.Offset, out var known ) )
			return known;

		var scaleField = item.FirstField( "scale", "size" );
		var deltaScaleField = item.FirstField( "dscale", "dsize" );
		var scale = Vector( item.Floats( scaleField ?? "size" ), 1 ) * (deltaScaleField is null ? Vector3.One : Vector( item.Floats( deltaScaleField ), 1 ));

		var mode = item.Int( "rotmode", 1 );
		var rotation = Rotation( mode, Vector( item.Floats( "rot" ) ), Quat( item.Floats( "quat" ) ), Vector( item.Floats( "rotAxis" ) ), item.Float( "rotAngle" ) );
		var delta = Rotation( mode, Vector( item.Floats( "drot" ) ), Quat( item.Floats( "dquat" ) ), Vector( item.Floats( "drotAxis" ) ), item.Float( "drotAngle" ) );

		var world = Matrix4x4.CreateScale( scale ) * rotation * delta;
		world.Translation = Vector( item.Floats( "loc" ) ) + Vector( item.Floats( "dloc" ) );

		var parent = item.Ref( "parent" );
		if ( parent.IsValid && depth < 64 )
		{
			var parentWorld = ObjectWorld( parent, depth + 1 );

			// Parented to a bone: the object hangs off the bone's tail
			if ( (item.Int( "partype" ) & 15) == 7 && FindBone( parent.Ref( "data" ), item.String( "parsubstr" ) ) is { IsValid: true } bone )
				parentWorld = Matrix4x4.CreateTranslation( 0, bone.Float( "length" ), 0 ) * Matrix( bone.Floats( "arm_mat" ) ) * parentWorld;

			world = world * Matrix( item.Floats( "parentinv" ) ) * parentWorld;
		}

		_worlds[item.Offset] = world;
		return world;
	}

	private static IEnumerable<BlendRef> Bones( BlendRef armature )
	{
		var stack = new Stack<BlendRef>( armature.List( "bonebase" ).Reverse() );
		while ( stack.Count > 0 )
		{
			var bone = stack.Pop();
			yield return bone;
			foreach ( var child in bone.List( "childbase" ).Reverse() )
				stack.Push( child );
		}
	}

	private static BlendRef FindBone( BlendRef armature, string name ) =>
		armature.IsNull ? default : Bones( armature ).FirstOrDefault( x => x.String( "name" ) == name );

	// ------------------------------------------------------------------ armatures

	private void ReadArmature( BlendRef item )
	{
		var armature = item.Ref( "data" );
		if ( armature.IsNull )
			return;

		var world = ObjectWorld( item );
		var channels = new Dictionary<string, BlendRef>( StringComparer.Ordinal );
		foreach ( var channel in item.Ref( "pose" ).List( "chanbase" ) )
			channels[channel.String( "name" )] = channel;

		var indices = new Dictionary<int, int>();
		foreach ( var bone in Bones( armature ) )
		{
			var name = bone.String( "name" );
			var unique = name;
			for ( var suffix = 2; _scene.Bones.Any( x => x.Name == unique ); suffix++ )
				unique = $"{name}_{suffix}";

			var rest = Matrix( bone.Floats( "arm_mat" ) );
			var parent = bone.Target( "parent" );
			indices[bone.Offset] = _scene.Bones.Count;
			_boneIndices[(item.Offset, name)] = _scene.Bones.Count;
			_scene.Bones.Add( new BlendBone
			{
				Name = unique,
				SourceName = name,
				Parent = parent is not null && indices.TryGetValue( parent.Offset, out var parentIndex ) ? parentIndex : -1,
				World = rest * world,
				Armature = item.IdName,
				ArmatureWorld = world,
				Rest = rest,
				InheritFlags = bone.Int( "flag" ),
				InheritScaleMode = bone.Int( "inherit_scale_mode" ),
			} );

			// The pose the file was saved in: what a channel an action doesn't key stays at
			if ( channels.TryGetValue( name, out var pose ) )
			{
				var added = _scene.Bones[^1];
				added.RotationMode = pose.Int( "rotmode" );
				added.PoseLocation = Vector( pose.Floats( "loc" ) );
				added.PoseScale = Vector( pose.Floats( "size" ), 1 );
				added.PoseEuler = Vector( pose.Floats( "eul" ) );
				added.PoseQuaternion = Quat( pose.Floats( "quat" ) );
				added.PoseAxis = Vector( pose.Floats( "rotAxis" ) );
				added.PoseAngle = pose.Float( "rotAngle" );
			}
		}
	}

	// ------------------------------------------------------------------ meshes

	private enum AttributeType { Other, Bool, Int8, Int16x2, Int32, Int32x2, Float, Float2, Float3, ColorByte, ColorFloat }

	private readonly record struct MeshAttribute( string Name, int Domain, AttributeType Type, int Offset, int Length, bool Single, bool Render );

	private const int DomainPoint = 0, DomainEdge = 1, DomainFace = 2, DomainCorner = 3;

	private List<MeshAttribute> ReadAttributes( BlendRef mesh )
	{
		var attributes = new List<MeshAttribute>();

		// 5.0 and later keep attributes in one list
		var storage = mesh.Sub( "attribute_storage" );
		var stored = storage.Ref( "dna_attributes" );
		if ( stored.IsValid )
		{
			var count = Math.Min( storage.Int( "dna_attributes_num" ), stored.BlockCount );
			for ( var index = 0; index < count; index++ )
			{
				var attribute = stored.At( index );
				var type = attribute.Int( "data_type" ) switch
				{
					0 => AttributeType.Bool,
					1 => AttributeType.Int8,
					2 => AttributeType.Int16x2,
					3 => AttributeType.Int32,
					4 => AttributeType.Int32x2,
					5 => AttributeType.Float,
					6 => AttributeType.Float2,
					7 => AttributeType.Float3,
					9 => AttributeType.ColorByte,
					10 => AttributeType.ColorFloat,
					_ => AttributeType.Other
				};

				// The value block is an AttributeArray, or an AttributeSingle that holds one value for every element
				var single = attribute.Int( "storage_type" ) == 1;
				var holder = attribute.Target( "data" );
				if ( holder is null )
					continue;

				var values = _file.RefTo( holder, _file.Struct( single ? "AttributeSingle" : "AttributeArray" ) ).Target( "data" );
				if ( values is null )
					continue;

				attributes.Add( new MeshAttribute( attribute.PointedString( "name" ), attribute.Int( "domain" ), type, values.Offset, values.Length, single, false ) );
			}
		}

		// Before that, and still for some data, each domain has layers
		string[] domains = ["vdata", "edata", "pdata", "ldata"];
		for ( var domain = 0; domain < domains.Length; domain++ )
		{
			var custom = mesh.Sub( domains[domain] );
			var layers = custom.Ref( "layers" );
			if ( layers.IsNull )
				continue;

			var count = Math.Min( custom.Int( "totlayer" ), layers.BlockCount );
			for ( var index = 0; index < count; index++ )
			{
				var layer = layers.At( index );
				var values = layer.Target( "data" );
				if ( values is null )
					continue;

				var layerType = layer.Int( "type" );
				var type = layerType switch
				{
					10 => AttributeType.Float,
					11 => AttributeType.Int32,
					17 => AttributeType.ColorByte,
					41 => AttributeType.Int16x2,
					45 => AttributeType.Int8,
					46 => AttributeType.Int32x2,
					47 => AttributeType.ColorFloat,
					48 => AttributeType.Float3,
					49 => AttributeType.Float2,
					50 => AttributeType.Bool,
					_ => AttributeType.Other
				};

				var name = layer.String( "name" );
				if ( layerType == 41 )
					name = "custom_normal";

				// Structure layers (vertices, loops, UVs with flags, weights) keep their number as the name
				if ( type == AttributeType.Other )
					name = $"#{layerType}:{name}";

				attributes.Add( new MeshAttribute( name, domain, type, values.Offset, values.Length, false, layer.Int( "active_rnd" ) != 0 ) );
			}
		}

		return attributes;
	}

	private ReadOnlySpan<T> Values<T>( MeshAttribute attribute ) where T : struct =>
		MemoryMarshal.Cast<byte, T>( _file.Data.AsSpan( attribute.Offset, attribute.Length ) );

	/// <summary>An attribute's values spread over its domain: a single-value one is repeated.</summary>
	private T[] Spread<T>( MeshAttribute attribute, int count ) where T : struct
	{
		var values = Values<T>( attribute );
		var result = new T[count];
		if ( attribute.Single && values.Length > 0 )
			Array.Fill( result, values[0] );
		else
			values[..Math.Min( count, values.Length )].CopyTo( result );

		return result;
	}

	private bool[] Flags( List<MeshAttribute> attributes, string name, int domain, int count )
	{
		var attribute = attributes.FirstOrDefault( x => x.Name == name && x.Domain == domain && x.Type == AttributeType.Bool );
		if ( attribute.Name is null )
			return null;

		var bytes = Spread<byte>( attribute, count );
		var flags = new bool[count];
		for ( var index = 0; index < count; index++ )
			flags[index] = bytes[index] != 0;

		return flags;
	}

	/// <summary>A layer of structures (vertices, loops, polygons before 4.0), from the mesh's layers or its old direct pointer.</summary>
	private BlendRef LegacyLayer( BlendRef mesh, List<MeshAttribute> attributes, int layerType, int domain, string pointer, string structName )
	{
		var type = _file.Struct( structName );
		if ( type is null )
			return default;

		var prefix = $"#{layerType}:";
		var layer = attributes.FirstOrDefault( x => x.Domain == domain && x.Name is not null && x.Name.StartsWith( prefix, StringComparison.Ordinal ) );
		if ( layer.Name is not null )
			return new BlendRef( _file, layer.Offset, type, mesh.Group, new BlendBlock { Offset = layer.Offset, Length = layer.Length, Count = layer.Length / Math.Max( 1, type.Size ) } );

		var block = mesh.Target( pointer );
		return block is null ? default : new BlendRef( _file, block.Offset, type, mesh.Group, block );
	}

	internal sealed class MeshData
	{
		public Vector3[] Positions;
		public int[] CornerVertices;
		public int[] FaceOffsets;
		public int[] FaceMaterials;
		public bool[] SharpFaces;
		public HashSet<ulong> SharpEdges = new( EdgeKeyComparer.Instance );
		public List<(string Name, Vector2[] Corners)> UvLayers = new();
		public Vector4[] CornerColors;
		public short[] EncodedNormals; // two per corner
		public Vector3[] FreeCornerNormals;
		public (int Group, float Weight)[][] Weights;
		public List<string> GroupNames = new();
		public List<(string Name, Vector3[] Positions, int Relative)> Keys = new();
		public int ReferenceKey = -1;
	}

	internal static ulong EdgeKey( int a, int b ) => a < b ? ((ulong)(uint)a << 32) | (uint)b : ((ulong)(uint)b << 32) | (uint)a;

	/// <summary>Edge keys are two nearby vertex numbers; the default hash of that collides badly.</summary>
	internal sealed class EdgeKeyComparer : IEqualityComparer<ulong>
	{
		public static readonly EdgeKeyComparer Instance = new();
		public bool Equals( ulong a, ulong b ) => a == b;
		public int GetHashCode( ulong key ) => (int)((key * 0x9E3779B97F4A7C15UL) >> 32);
	}

	private MeshData ReadMeshData( BlendRef mesh, BlendRef owner )
	{
		var data = new MeshData();
		var attributes = ReadAttributes( mesh );
		var vertexCount = mesh.Int( "totvert" );
		var edgeCount = mesh.Int( "totedge" );
		var faceCount = mesh.Int( mesh.FirstField( "totpoly", "faces_num" ) ?? "totpoly" );
		var cornerCount = mesh.Int( mesh.FirstField( "totloop", "corners_num" ) ?? "totloop" );

		MeshAttribute Find( string name, int domain, AttributeType type ) =>
			attributes.FirstOrDefault( x => x.Name == name && x.Domain == domain && x.Type == type );

		// Positions
		if ( Find( "position", DomainPoint, AttributeType.Float3 ) is { Name: not null } positions )
		{
			data.Positions = Spread<Vector3>( positions, vertexCount );
		}
		else
		{
			var vertices = LegacyLayer( mesh, attributes, 0, DomainPoint, "mvert", "MVert" );
			if ( vertices.IsNull && vertexCount > 0 )
				throw new InvalidDataException( "it has no vertex positions." );

			data.Positions = new Vector3[vertexCount];
			for ( var index = 0; index < vertexCount; index++ )
				data.Positions[index] = Vector( vertices.At( index ).Floats( "co" ) );
		}

		// Faces
		BlendRef polygons = default;
		if ( Find( ".corner_vert", DomainCorner, AttributeType.Int32 ) is { Name: not null } cornerVertices )
		{
			data.CornerVertices = Spread<int>( cornerVertices, cornerCount );
		}
		else
		{
			var loops = LegacyLayer( mesh, attributes, 26, DomainCorner, "mloop", "MLoop" );
			if ( loops.IsNull && cornerCount > 0 )
				throw new InvalidDataException( faceCount == 0 && mesh.Int( "totface" ) > 0
					? "it was saved by a Blender older than 2.63. Open and save it in a newer one."
					: "it has no faces that can be read." );

			data.CornerVertices = new int[cornerCount];
			for ( var index = 0; index < cornerCount; index++ )
				data.CornerVertices[index] = loops.At( index ).Int( "v" );
		}

		var offsets = MemoryMarshal.Cast<byte, int>( mesh.Bytes( mesh.FirstField( "poly_offset_indices", "face_offset_indices" ) ?? "poly_offset_indices" ) );
		data.FaceOffsets = new int[faceCount + 1];
		data.FaceMaterials = new int[faceCount];
		if ( offsets.Length >= faceCount + 1 && faceCount > 0 )
		{
			offsets[..(faceCount + 1)].CopyTo( data.FaceOffsets );
		}
		else if ( faceCount > 0 )
		{
			polygons = LegacyLayer( mesh, attributes, 25, DomainFace, "mpoly", "MPoly" );
			if ( polygons.IsNull )
				throw new InvalidDataException( "it has no faces that can be read." );

			data.SharpFaces = new bool[faceCount];
			for ( var index = 0; index < faceCount; index++ )
			{
				var polygon = polygons.At( index );
				data.FaceOffsets[index] = polygon.Int( "loopstart" );
				data.FaceOffsets[index + 1] = data.FaceOffsets[index] + polygon.Int( "totloop" );
				data.FaceMaterials[index] = polygon.Int( "mat_nr" );
				data.SharpFaces[index] = (polygon.Int( "flag" ) & 1) == 0;
			}
		}

		data.FaceOffsets[faceCount] = Math.Min( data.FaceOffsets[faceCount], cornerCount );
		for ( var index = 0; index < faceCount; index++ )
		{
			if ( data.FaceOffsets[index] < 0 || data.FaceOffsets[index] > data.FaceOffsets[index + 1] )
				throw new InvalidDataException( "its face list is damaged." );
		}

		foreach ( var vertex in data.CornerVertices )
		{
			if ( (uint)vertex >= (uint)vertexCount )
				throw new InvalidDataException( "a face uses a vertex that doesn't exist." );
		}

		if ( Find( "material_index", DomainFace, AttributeType.Int32 ) is { Name: not null } materialIndex )
			data.FaceMaterials = Spread<int>( materialIndex, faceCount );

		data.SharpFaces = Flags( attributes, "sharp_face", DomainFace, faceCount ) ?? data.SharpFaces ?? new bool[faceCount];

		// Sharp edges. Before 4.1 they only counted with Auto Smooth on, which also split edges past an angle.
		var autoSmooth = _file.Version >= 401 || (mesh.Int( "flag" ) & 32) != 0;
		var sharpEdges = Flags( attributes, "sharp_edge", DomainEdge, edgeCount );
		if ( Find( ".edge_verts", DomainEdge, AttributeType.Int32x2 ) is { Name: not null } edgeVertices )
		{
			if ( sharpEdges is not null && autoSmooth )
			{
				var pairs = Spread<int>( edgeVertices with { Single = false }, edgeCount * 2 );
				for ( var index = 0; index < edgeCount; index++ )
				{
					if ( sharpEdges[index] )
						data.SharpEdges.Add( EdgeKey( pairs[index * 2], pairs[index * 2 + 1] ) );
				}
			}
		}
		else if ( autoSmooth )
		{
			var edges = LegacyLayer( mesh, attributes, 3, DomainEdge, "medge", "MEdge" );
			for ( var index = 0; edges.IsValid && index < edgeCount; index++ )
			{
				var edge = edges.At( index );
				if ( (sharpEdges is not null && sharpEdges[index]) || (sharpEdges is null && (edge.Int( "flag" ) & 512) != 0) )
					data.SharpEdges.Add( EdgeKey( edge.Int( "v1" ), edge.Int( "v2" ) ) );
			}
		}

		if ( _file.Version < 401 && autoSmooth )
			BlendNormals.MarkSharpByAngle( data.Positions, data.CornerVertices, data.FaceOffsets, data.SharpFaces, data.SharpEdges, mesh.Float( "smoothresh", MathF.PI ) );

		// UV maps, the one that renders first
		var renderUv = mesh.PointedString( "default_uv_map_attribute" );
		var uvLayers = new List<(string Name, Vector2[] Corners, bool Render)>();
		foreach ( var attribute in attributes.Where( x => x.Domain == DomainCorner ) )
		{
			if ( attribute.Type == AttributeType.Float2 && !attribute.Name.StartsWith( '.' ) )
			{
				uvLayers.Add( (attribute.Name, Spread<Vector2>( attribute, cornerCount ), attribute.Render || attribute.Name == renderUv) );
			}
			else if ( attribute.Name.StartsWith( "#16:", StringComparison.Ordinal ) && _file.Struct( "MLoopUV" ) is { Size: > 0 } uvStruct )
			{
				var corners = new Vector2[cornerCount];
				var floats = MemoryMarshal.Cast<byte, float>( _file.Data.AsSpan( attribute.Offset, attribute.Length ) );
				var stride = uvStruct.Size / 4;
				for ( var index = 0; index < cornerCount && (index * stride + 1) < floats.Length; index++ )
					corners[index] = new Vector2( floats[index * stride], floats[index * stride + 1] );

				uvLayers.Add( (attribute.Name[4..], corners, attribute.Render) );
			}
		}

		foreach ( var (name, corners, _) in uvLayers.OrderByDescending( x => x.Render ) )
			data.UvLayers.Add( (name, corners) );

		// Colours: the one that renders, else the first
		var renderColor = mesh.PointedString( "default_color_attribute" );
		var colors = attributes.Where( x => x.Type is AttributeType.ColorByte or AttributeType.ColorFloat && x.Domain is DomainCorner or DomainPoint && !x.Name.StartsWith( '.' ) )
			.OrderByDescending( x => x.Name == renderColor || x.Render ).FirstOrDefault();
		if ( colors.Name is not null )
		{
			var count = colors.Domain == DomainCorner ? cornerCount : vertexCount;
			var values = new Vector4[count];
			if ( colors.Type == AttributeType.ColorFloat )
			{
				values = Spread<Vector4>( colors, count );
			}
			else
			{
				var bytes = Spread<uint>( colors, count );
				for ( var index = 0; index < count; index++ )
				{
					var packed = bytes[index];
					values[index] = new Vector4( SrgbToLinear( (packed & 0xFF) / 255f ), SrgbToLinear( ((packed >> 8) & 0xFF) / 255f ), SrgbToLinear( ((packed >> 16) & 0xFF) / 255f ), (packed >> 24) / 255f );
				}
			}

			data.CornerColors = colors.Domain == DomainCorner ? values : data.CornerVertices.Select( x => values[x] ).ToArray();
		}

		// Custom normals: encoded against each corner's own normal, or (4.5 and later) plain vectors
		if ( autoSmooth )
		{
			if ( Find( "custom_normal", DomainCorner, AttributeType.Int16x2 ) is { Name: not null } encoded )
				data.EncodedNormals = Spread<short>( encoded with { Single = false }, cornerCount * 2 );
			else if ( Find( "custom_normal", DomainCorner, AttributeType.Float3 ) is { Name: not null } freeCorner )
				data.FreeCornerNormals = Spread<Vector3>( freeCorner, cornerCount );
			else if ( Find( "custom_normal", DomainPoint, AttributeType.Float3 ) is { Name: not null } freePoint )
			{
				var perVertex = Spread<Vector3>( freePoint, vertexCount );
				data.FreeCornerNormals = data.CornerVertices.Select( x => perVertex[x] ).ToArray();
			}
		}

		// Vertex groups
		foreach ( var group in mesh.List( "vertex_group_names" ) )
			data.GroupNames.Add( group.String( "name" ) );

		if ( data.GroupNames.Count == 0 )
		{
			foreach ( var group in owner.List( "defbase" ) )
				data.GroupNames.Add( group.String( "name" ) );
		}

		var deform = LegacyLayer( mesh, attributes, 2, DomainPoint, "dvert", "MDeformVert" );
		if ( deform.IsValid && data.GroupNames.Count > 0 && _file.Struct( "MDeformWeight" ) is { Size: 8 } )
		{
			data.Weights = new (int, float)[vertexCount][];
			var available = Math.Min( vertexCount, deform.BlockCount );
			for ( var index = 0; index < available; index++ )
			{
				var vertex = deform.At( index );
				var count = vertex.Int( "totweight" );
				var bytes = vertex.Bytes( "dw" );
				count = Math.Min( count, bytes.Length / 8 );
				if ( count <= 0 )
					continue;

				var weights = new (int, float)[count];
				for ( var weight = 0; weight < count; weight++ )
					weights[weight] = (BitConverter.ToInt32( bytes.Slice( weight * 8, 4 ) ), BitConverter.ToSingle( bytes.Slice( weight * 8 + 4, 4 ) ));

				data.Weights[index] = weights;
			}
		}

		// Shape keys
		var key = mesh.Ref( "key" );
		if ( key.IsValid )
		{
			var reference = key.Target( "refkey" );
			foreach ( var block in key.List( "block" ) )
			{
				var floats = MemoryMarshal.Cast<byte, float>( block.Bytes( "data" ) );
				if ( block.Int( "totelem" ) != vertexCount || floats.Length < vertexCount * 3 )
					continue;

				if ( reference is not null && block.Offset == reference.Offset )
					data.ReferenceKey = data.Keys.Count;

				data.Keys.Add( (block.String( "name" ), MemoryMarshal.Cast<float, Vector3>( floats[..(vertexCount * 3)] ).ToArray(), block.Int( "relative" )) );
			}
		}

		return data;
	}

	internal static float SrgbToLinear( float value ) =>
		value <= 0.04045f ? value / 12.92f : MathF.Pow( (value + 0.055f) / 1.055f, 2.4f );

	private void ReadMeshObject( BlendRef item )
	{
		var mesh = item.Ref( "data" );
		if ( mesh.IsNull || mesh.Type.Name != "Mesh" )
			return;

		var name = item.IdName;
		var data = ReadMeshData( mesh, item );
		if ( data.FaceOffsets.Length <= 1 || data.Positions.Length == 0 )
			return;

		// Rest shape: the reference shape key when there are keys, as the mesh may be saved showing another
		if ( data.ReferenceKey >= 0 )
			data.Positions = data.Keys[data.ReferenceKey].Positions;

		// Modifiers
		BlendRef armatureObject = default;
		foreach ( var modifier in item.List( "modifiers" ) )
		{
			// Bit 0 shows the modifier in the viewport, bit 1 in renders
			if ( (modifier.Int( "modifier.mode", 3 ) & 3) == 0 )
				continue;

			switch ( modifier.Type.Name )
			{
				case "ArmatureModifierData":
					if ( armatureObject.IsNull )
						armatureObject = modifier.Ref( "object" );
					break;

				case "MirrorModifierData":
					BlendModifiers.Mirror( data, modifier, name, _scene.Warnings );
					break;

				case "NodesModifierData" when SmoothByAngle( modifier ) is { } angle:
					BlendNormals.SmoothByAngle( data.Positions, data.CornerVertices, data.FaceOffsets, data.SharpFaces, data.SharpEdges, angle );
					break;

				default:
					_scene.Warnings.Add( $"'{name}' has a {ModifierName( modifier )} modifier, which isn't applied: apply it in Blender to import its result." );
					break;
			}
		}

		var parent = item.Ref( "parent" );
		var parentType = item.Int( "partype" ) & 15;
		if ( armatureObject.IsNull && parent.IsValid && parentType == 4 && parent.Int( "type" ) == ObjectArmature )
			armatureObject = parent;

		var world = ObjectWorld( item );
		var result = new BlendMesh { Name = name };

		// Geometry in world space; a mirrored object turns its faces inside out
		var flipped = world.GetDeterminant() < 0;
		result.Positions = new Vector3[data.Positions.Length];
		for ( var index = 0; index < data.Positions.Length; index++ )
			result.Positions[index] = Vector3.Transform( data.Positions[index], world );

		var normals = BlendNormals.CornerNormals( data.Positions, data.CornerVertices, data.FaceOffsets, data.SharpFaces, data.SharpEdges, data.EncodedNormals, data.FreeCornerNormals );
		Matrix4x4.Invert( world, out var inverse );
		var normalMatrix = Matrix4x4.Transpose( inverse );
		for ( var index = 0; index < normals.Length; index++ )
		{
			var normal = Vector3.TransformNormal( normals[index], normalMatrix );
			normals[index] = normal.LengthSquared() > 1e-20f ? Vector3.Normalize( normal ) : Vector3.UnitZ;
		}

		result.CornerVertices = data.CornerVertices;
		result.FaceOffsets = data.FaceOffsets;
		result.CornerNormals = normals;
		result.UvLayers.AddRange( data.UvLayers );
		result.CornerColors = data.CornerColors;

		if ( flipped )
			FlipFaces( result );

		// Materials: a slot is the mesh's, or the object's where the object overrides it
		var slotCount = Math.Max( item.Int( "totcol" ), mesh.Int( "totcol" ) );
		var meshSlots = mesh.PointerArray( "mat", slotCount );
		var objectSlots = item.PointerArray( "mat", slotCount );
		var objectBits = item.Bytes( "matbits" );
		var slots = new int[slotCount];
		for ( var slot = 0; slot < slotCount; slot++ )
		{
			var useObject = slot < objectBits.Length && objectBits[slot] != 0;
			var material = useObject ? (slot < objectSlots.Count ? objectSlots[slot] : default) : (slot < meshSlots.Count ? meshSlots[slot] : default);
			slots[slot] = material.IsValid ? MaterialIndex( material ) : -1;
		}

		result.FaceMaterials = new int[result.FaceCount];
		for ( var face = 0; face < result.FaceMaterials.Length; face++ )
		{
			var slot = face < data.FaceMaterials.Length ? data.FaceMaterials[face] : 0;
			result.FaceMaterials[face] = slotCount == 0 ? -1 : slots[Math.Clamp( slot, 0, slotCount - 1 )];
		}

		// Skin
		if ( armatureObject.IsValid && data.Weights is not null )
		{
			var groupBones = data.GroupNames.Select( x => _boneIndices.TryGetValue( (armatureObject.Offset, x), out var bone ) ? bone : -1 ).ToArray();
			var fallback = _boneIndices.Where( x => x.Key.Armature == armatureObject.Offset ).Select( x => x.Value ).DefaultIfEmpty( -1 ).Min();
			if ( fallback >= 0 )
			{
				result.Weights = new (int, float)[data.Positions.Length][];
				var influences = new List<(int Bone, float Weight)>();
				for ( var vertex = 0; vertex < result.Weights.Length; vertex++ )
				{
					influences.Clear();
					foreach ( var (group, weight) in data.Weights[vertex] ?? [] )
					{
						if ( (uint)group < (uint)groupBones.Length && groupBones[group] >= 0 && weight > 0 )
							influences.Add( (groupBones[group], weight) );
					}

					influences.Sort( ( a, b ) => b.Weight.CompareTo( a.Weight ) );
					if ( influences.Count > BlendMesh.MaxInfluences )
						influences.RemoveRange( BlendMesh.MaxInfluences, influences.Count - BlendMesh.MaxInfluences );

					var total = influences.Sum( x => x.Weight );
					result.Weights[vertex] = total > 0
						? influences.Select( x => (x.Bone, x.Weight / total) ).ToArray()
						: [(fallback, 1f)]; // Blender leaves an unweighted vertex where it is; here it follows the root
				}
			}
		}
		else if ( parent.IsValid && parentType == 7 && _boneIndices.TryGetValue( (parent.Offset, item.String( "parsubstr" )), out var parentBone ) )
		{
			// Parented to a bone: the whole mesh moves with it
			result.Weights = new (int, float)[data.Positions.Length][];
			Array.Fill( result.Weights, [(parentBone, 1f)] );
		}

		// Shape keys, as offsets from the shape each is relative to
		for ( var index = 0; index < data.Keys.Count; index++ )
		{
			if ( index == data.ReferenceKey )
				continue;

			var (keyName, positions, relative) = data.Keys[index];
			var basis = (uint)relative < (uint)data.Keys.Count ? data.Keys[relative].Positions : data.Positions;
			var deltas = new Vector3[positions.Length];
			for ( var vertex = 0; vertex < deltas.Length; vertex++ )
				deltas[vertex] = Vector3.TransformNormal( positions[vertex] - basis[vertex], world );

			result.ShapeKeys.Add( new BlendShapeKey { Name = keyName, Deltas = deltas } );
		}

		_scene.Meshes.Add( result );
	}

	private static void FlipFaces( BlendMesh mesh )
	{
		for ( var face = 0; face < mesh.FaceCount; face++ )
		{
			// Keep each face's first corner, reverse the rest
			var start = mesh.FaceOffsets[face] + 1;
			var length = mesh.FaceOffsets[face + 1] - start;
			if ( length < 2 )
				continue;

			Array.Reverse( mesh.CornerVertices, start, length );

			Array.Reverse( mesh.CornerNormals, start, length );
			foreach ( var (_, corners) in mesh.UvLayers )
				Array.Reverse( corners, start, length );

			if ( mesh.CornerColors is not null )
				Array.Reverse( mesh.CornerColors, start, length );
		}
	}

	private static string ModifierName( BlendRef modifier )
	{
		var name = modifier.Type.Name;
		return name.EndsWith( "ModifierData", StringComparison.Ordinal ) ? name[..^"ModifierData".Length] : name;
	}

	/// <summary>The angle of a "Smooth by Angle" modifier (Blender 4.1's replacement for Auto Smooth), or null for other node groups.</summary>
	private static float? SmoothByAngle( BlendRef modifier )
	{
		var group = modifier.Ref( "node_group" );
		if ( group.IsNull || !group.IdName.StartsWith( "Smooth by Angle", StringComparison.Ordinal ) )
			return null;

		// The inputs are custom properties; the angle is the only float among them
		foreach ( var property in modifier.Ref( "settings.properties" ).List( "data.group" ) )
		{
			// IDP_FLOAT is 2; its value lives in the first of the two value fields
			if ( property.Int( "type" ) == 2 )
				return BitConverter.Int32BitsToSingle( property.Int( "data.val" ) );
		}

		return MathF.PI / 6;
	}
}
