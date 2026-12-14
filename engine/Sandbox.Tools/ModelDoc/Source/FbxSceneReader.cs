using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace Sandbox.ModelDoc.Source;

using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

/// <summary>Turns an FBX node tree into a <see cref="SourceScene"/>.</summary>
internal static class FbxSceneReader
{
	// FBX time is counted in these per second
	private const double TicksPerSecond = 46186158000.0;

	private sealed class FbxObject
	{
		public long Id;
		public string Name;
		public string Class;    // the node name: Model, Geometry, Deformer, AnimationStack...
		public string SubType;  // Mesh, LimbNode, Null, Skin, Cluster, BlendShapeChannel...
		public FbxNode Node;
		public FbxObject Parent; // Model hierarchy
		public readonly List<FbxObject> Children = new();
		public readonly List<FbxObject> Sources = new(); // objects connected into this one (e.g. Geometry into its Model)
		public readonly List<FbxObject> Targets = new(); // objects this one is connected into
		public Dictionary<string, FbxNode> Properties;
		public Matrix4x4? Global;
	}

	public static SourceScene Read( byte[] data )
	{
		if ( !FbxDocument.IsFbx( data ) )
			throw new InvalidDataException( "Not an FBX file." );

		var root = FbxDocument.Parse( data );
		var objects = ReadObjects( root );
		Connect( root, objects );

		var settings = ReadProperties( root.Child( "GlobalSettings" ) );
		var axes = AxisConversion( settings );
		var scene = new SourceScene();

		var models = objects.Values.Where( x => x.Class == "Model" ).ToList();

		ReadMeshes( scene, models, axes );
		ReadBones( scene, objects.Values, models, axes );
		ReadMorphChannels( scene, objects.Values );
		ReadTakes( scene, root, objects.Values, settings );

		return scene;
	}

	private static Dictionary<long, FbxObject> ReadObjects( FbxNode root )
	{
		var objects = new Dictionary<long, FbxObject>();
		var section = root.Child( "Objects" );
		if ( section is null )
			return objects;

		foreach ( var node in section.Children )
		{
			// FBX 6 ASCII names objects by string ("Model::Foo") instead of ids
			var hasId = node.Property( 0 ) is long;
			var fullName = hasId ? node.String( 1 ) : node.String( 0 );
			var subType = hasId ? node.String( 2 ) : node.String( 1 );
			var id = hasId ? node.Long( 0 ) : StableId( fullName );

			objects[id] = new FbxObject
			{
				Id = id,
				Name = CleanName( fullName ),
				Class = node.Name,
				SubType = subType,
				Node = node,
				Properties = ReadProperties( node ),
			};
		}

		return objects;
	}

	private static long StableId( string name )
	{
		// Only used for FBX 6, where connections name objects by string
		long hash = 1469598103934665603;
		foreach ( var c in name )
			hash = (hash ^ c) * 1099511628211;

		return hash;
	}

	// Binary names are "Name\0\x01Class", ASCII ones "Class::Name"
	internal static string CleanName( string name )
	{
		if ( string.IsNullOrEmpty( name ) )
			return "";

		var binary = name.IndexOf( "\0\u0001", StringComparison.Ordinal );
		if ( binary >= 0 )
			return name[..binary];

		var ascii = name.IndexOf( "::", StringComparison.Ordinal );
		return ascii >= 0 ? name[(ascii + 2)..] : name;
	}

	private static void Connect( FbxNode root, Dictionary<long, FbxObject> objects )
	{
		var connections = root.Child( "Connections" );
		if ( connections is null )
			return;

		foreach ( var connection in connections.ChildrenNamed( "C" ).Concat( connections.ChildrenNamed( "Connect" ) ) )
		{
			var kind = connection.String( 0 );
			long childId, parentId;
			if ( connection.Property( 1 ) is string childName )
			{
				childId = StableId( childName );
				parentId = connection.Property( 2 ) is string parentName ? StableId( parentName ) : 0;
			}
			else
			{
				childId = connection.Long( 1 );
				parentId = connection.Long( 2 );
			}

			if ( !objects.TryGetValue( childId, out var child ) )
				continue;

			if ( !objects.TryGetValue( parentId, out var parent ) )
				continue; // connected to the scene root

			if ( kind == "OO" && child.Class == "Model" && parent.Class == "Model" )
			{
				child.Parent = parent;
				parent.Children.Add( child );
				continue;
			}

			parent.Sources.Add( child );
			child.Targets.Add( parent );
		}
	}

	private static Dictionary<string, FbxNode> ReadProperties( FbxNode node )
	{
		var properties = new Dictionary<string, FbxNode>( StringComparer.Ordinal );
		var block = node?.Child( "Properties70" ) ?? node?.Child( "Properties60" );
		if ( block is null )
			return properties;

		foreach ( var property in block.Children )
			properties[property.String( 0 )] = property;

		return properties;
	}

	// Properties70 values start at index 4, Properties60 ones at index 3
	private static int ValueIndex( FbxNode property ) => property.Name == "P" ? 4 : 3;

	private static double Number( Dictionary<string, FbxNode> properties, string name, double fallback )
	{
		if ( !properties.TryGetValue( name, out var property ) )
			return fallback;

		return property.Double( ValueIndex( property ) );
	}

	private static Vector3 Vector( Dictionary<string, FbxNode> properties, string name, Vector3 fallback )
	{
		if ( !properties.TryGetValue( name, out var property ) )
			return fallback;

		var index = ValueIndex( property );
		return new Vector3( (float)property.Double( index ), (float)property.Double( index + 1 ), (float)property.Double( index + 2 ) );
	}

	/// <summary>
	/// Maps the file's axes onto the engine's: the file's front axis becomes +X, its up axis +Z. Units are left alone,
	/// as the model compiler does (one file unit is one engine unit).
	/// </summary>
	private static Matrix4x4 AxisConversion( Dictionary<string, FbxNode> settings )
	{
		var up = Axis( (int)Number( settings, "UpAxis", 1 ), (int)Number( settings, "UpAxisSign", 1 ) );
		var front = Axis( (int)Number( settings, "FrontAxis", 2 ), (int)Number( settings, "FrontAxisSign", 1 ) );
		var left = Vector3.Cross( up, front );

		// Rows are where each file axis lands; a file vector v maps to v.x*row0 + v.y*row1 + v.z*row2
		var fileToEngine = new Matrix4x4(
			front.X, left.X, up.X, 0,
			front.Y, left.Y, up.Y, 0,
			front.Z, left.Z, up.Z, 0,
			0, 0, 0, 1 );

		return fileToEngine;
	}

	private static Vector3 Axis( int axis, int sign )
	{
		var value = sign < 0 ? -1f : 1f;
		return axis switch
		{
			0 => new Vector3( value, 0, 0 ),
			2 => new Vector3( 0, 0, value ),
			_ => new Vector3( 0, value, 0 ),
		};
	}

	private static Matrix4x4 EulerXYZ( Vector3 degrees ) => Euler( degrees, 0 );

	// Row-vector matrices: the first axis of the order is applied first
	private static Matrix4x4 Euler( Vector3 degrees, int order )
	{
		var x = Matrix4x4.CreateRotationX( degrees.X * MathF.PI / 180f );
		var y = Matrix4x4.CreateRotationY( degrees.Y * MathF.PI / 180f );
		var z = Matrix4x4.CreateRotationZ( degrees.Z * MathF.PI / 180f );

		return order switch
		{
			1 => x * z * y, // XZY
			2 => y * z * x, // YZX
			3 => y * x * z, // YXZ
			4 => z * x * y, // ZXY
			5 => z * y * x, // ZYX
			_ => x * y * z, // XYZ and spheric
		};
	}

	/// <summary>The node's transform relative to its parent, row-vector convention.</summary>
	private static Matrix4x4 LocalTransform( FbxObject model )
	{
		var p = model.Properties;
		var translation = Vector( p, "Lcl Translation", Vector3.Zero );
		var rotation = Vector( p, "Lcl Rotation", Vector3.Zero );
		var scaling = Vector( p, "Lcl Scaling", Vector3.One );

		// Pre and post rotation only count when RotationActive is set
		var rotationActive = Number( p, "RotationActive", 0 ) != 0;
		var preRotation = rotationActive ? Vector( p, "PreRotation", Vector3.Zero ) : Vector3.Zero;
		var postRotation = rotationActive ? Vector( p, "PostRotation", Vector3.Zero ) : Vector3.Zero;
		var order = rotationActive ? (int)Number( p, "RotationOrder", 0 ) : 0;

		var rotationOffset = Vector( p, "RotationOffset", Vector3.Zero );
		var rotationPivot = Vector( p, "RotationPivot", Vector3.Zero );
		var scalingOffset = Vector( p, "ScalingOffset", Vector3.Zero );
		var scalingPivot = Vector( p, "ScalingPivot", Vector3.Zero );

		Matrix4x4.Invert( EulerXYZ( postRotation ), out var postInverse );

		// FBX: T * Roff * Rp * Rpre * R * Rpost^-1 * Rp^-1 * Soff * Sp * S * Sp^-1, reversed for row vectors
		return Matrix4x4.CreateTranslation( -scalingPivot )
			* Matrix4x4.CreateScale( scaling )
			* Matrix4x4.CreateTranslation( scalingPivot )
			* Matrix4x4.CreateTranslation( scalingOffset )
			* Matrix4x4.CreateTranslation( -rotationPivot )
			* postInverse
			* Euler( rotation, order )
			* EulerXYZ( preRotation )
			* Matrix4x4.CreateTranslation( rotationPivot )
			* Matrix4x4.CreateTranslation( rotationOffset )
			* Matrix4x4.CreateTranslation( translation );
	}

	private static Matrix4x4 GlobalTransform( FbxObject model )
	{
		if ( model.Global is { } cached )
			return cached;

		var local = LocalTransform( model );
		var global = model.Parent is null ? local : local * GlobalTransform( model.Parent );
		model.Global = global;
		return global;
	}

	private static Matrix4x4 GeometricTransform( FbxObject model )
	{
		var p = model.Properties;
		return Matrix4x4.CreateScale( Vector( p, "GeometricScaling", Vector3.One ) )
			* EulerXYZ( Vector( p, "GeometricRotation", Vector3.Zero ) )
			* Matrix4x4.CreateTranslation( Vector( p, "GeometricTranslation", Vector3.Zero ) );
	}

	private static void ReadMeshes( SourceScene scene, List<FbxObject> models, Matrix4x4 axes )
	{
		foreach ( var model in models )
		{
			var geometry = model.Sources.FirstOrDefault( x => x.Class == "Geometry" && x.SubType == "Mesh" );
			if ( geometry is null )
			{
				// FBX 6 keeps the geometry inside the model node
				if ( model.SubType != "Mesh" || model.Node.Child( "Vertices" ) is null )
					continue;

				geometry = model;
			}

			var mesh = new SourceSceneMesh { Name = model.Name };
			var vertices = geometry.Node.Doubles( "Vertices" );
			var polygonIndices = geometry.Node.Longs( "PolygonVertexIndex" );
			var transform = GeometricTransform( model ) * GlobalTransform( model ) * axes;

			var positions = new Vector3[vertices.Length / 3];
			for ( var index = 0; index < positions.Length; index++ )
			{
				var point = new Vector3( (float)vertices[index * 3], (float)vertices[index * 3 + 1], (float)vertices[index * 3 + 2] );
				positions[index] = Vector3.Transform( point, transform );
			}

			var indices = new List<uint>( polygonIndices.Length );
			var polygon = new List<uint>( 8 );
			foreach ( var raw in polygonIndices )
			{
				var end = raw < 0;
				var vertex = end ? ~raw : raw;
				if ( vertex >= 0 && vertex < positions.Length )
					polygon.Add( (uint)vertex );

				if ( !end )
					continue;

				SourceSceneReader.AddPolygon( indices, polygon );
				polygon.Clear();
			}

			mesh.Positions = positions;
			mesh.Indices = indices.ToArray();
			mesh.Streams.AddRange( Streams( geometry ) );
			scene.Meshes.Add( mesh );

			foreach ( var material in model.Sources.Where( x => x.Class == "Material" ) )
				scene.AddMaterial( material.Name );
		}
	}

	private static IEnumerable<string> Streams( FbxObject geometry )
	{
		yield return "position$0";

		var node = geometry.Node;
		if ( node.Child( "LayerElementNormal" ) is not null )
			yield return "normal$0";

		if ( node.Child( "LayerElementTangent" ) is not null )
			yield return "tangent$0";

		var uv = 0;
		foreach ( var _ in node.ChildrenNamed( "LayerElementUV" ) )
			yield return $"texcoord${uv++}";

		var color = 0;
		foreach ( var _ in node.ChildrenNamed( "LayerElementColor" ) )
			yield return $"color${color++}";

		if ( geometry.Sources.Any( x => x.Class == "Deformer" && x.SubType == "Skin" ) )
		{
			yield return "blendindices$0";
			yield return "blendweights$0";
		}
	}

	private static void ReadBones( SourceScene scene, IEnumerable<FbxObject> objects, List<FbxObject> models, Matrix4x4 axes )
	{
		// Bones are the skeleton nodes, the nodes skin clusters bind to, and everything above those
		var isBone = new HashSet<FbxObject>();
		foreach ( var model in models )
		{
			if ( model.SubType is "LimbNode" or "Root" )
				isBone.Add( model );
		}

		foreach ( var cluster in objects.Where( x => x.Class == "Deformer" && x.SubType == "Cluster" ) )
		{
			foreach ( var link in cluster.Sources.Where( x => x.Class == "Model" ) )
				isBone.Add( link );
		}

		foreach ( var bone in isBone.ToList() )
		{
			for ( var parent = bone.Parent; parent is not null; parent = parent.Parent )
			{
				if ( parent.SubType is "Mesh" )
					continue;

				isBone.Add( parent );
			}
		}

		if ( isBone.Count == 0 )
			return;

		void Visit( FbxObject model, FbxObject boneParent )
		{
			var parentForChildren = boneParent;
			if ( isBone.Contains( model ) )
			{
				// Scale is dropped (bones are position and rotation only), so an armature scaled by 100 still lays its
				// bones out at their real distances: locals come from the unscaled world frames.
				Decompose( GlobalTransform( model ) * axes, out var worldPosition, out var worldRotation );
				var position = worldPosition;
				var rotation = worldRotation;
				if ( boneParent is not null )
				{
					Decompose( GlobalTransform( boneParent ) * axes, out var parentPosition, out var parentRotation );
					var inverse = Quaternion.Inverse( parentRotation );
					position = Vector3.Transform( worldPosition - parentPosition, inverse );
					rotation = Quaternion.Normalize( inverse * worldRotation );
				}

				scene.Bones.Add( new SourceSceneBone( model.Name, boneParent?.Name ?? "", position, rotation ) );
				parentForChildren = model;
			}

			foreach ( var child in model.Children )
				Visit( child, parentForChildren );
		}

		foreach ( var model in models.Where( x => x.Parent is null ) )
			Visit( model, null );
	}

	private static void Decompose( Matrix4x4 matrix, out Vector3 position, out Quaternion rotation )
	{
		if ( Matrix4x4.Decompose( matrix, out _, out rotation, out position ) )
		{
			rotation = Quaternion.Normalize( rotation );
			return;
		}

		// Negative or degenerate scale: take the rotation from the normalised axes
		position = matrix.Translation;
		var x = Vector3.Normalize( new Vector3( matrix.M11, matrix.M12, matrix.M13 ) );
		var y = Vector3.Normalize( new Vector3( matrix.M21, matrix.M22, matrix.M23 ) );
		var z = Vector3.Cross( x, y );
		y = Vector3.Cross( z, x );
		var basis = new Matrix4x4( x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1 );
		rotation = Quaternion.Normalize( Quaternion.CreateFromRotationMatrix( basis ) );
	}

	private static void ReadMorphChannels( SourceScene scene, IEnumerable<FbxObject> objects )
	{
		var seen = new HashSet<string>( StringComparer.Ordinal );
		foreach ( var channel in objects.Where( x => x.Class == "Deformer" && x.SubType == "BlendShapeChannel" ) )
		{
			// Exporters often prefix the channel with its blend shape deformer's name ("Body.smile")
			var name = channel.Name;
			var dot = name.LastIndexOf( '.' );
			if ( dot >= 0 && dot < name.Length - 1 )
				name = name[(dot + 1)..];

			if ( seen.Add( name ) )
				scene.MorphChannels.Add( name );
		}
	}

	private static void ReadTakes( SourceScene scene, FbxNode root, IEnumerable<FbxObject> objects, Dictionary<string, FbxNode> settings )
	{
		var frameRate = FrameRate( settings );

		foreach ( var stack in objects.Where( x => x.Class == "AnimationStack" ) )
		{
			var start = Number( stack.Properties, "LocalStart", Number( stack.Properties, "ReferenceStart", 0 ) );
			var stop = Number( stack.Properties, "LocalStop", Number( stack.Properties, "ReferenceStop", 0 ) );
			scene.Takes.Add( new SourceSceneTake( stack.Name, FrameCount( start, stop, frameRate ), frameRate ) );
		}

		if ( scene.Takes.Count > 0 )
			return;

		// FBX 6 lists takes in a Takes section
		foreach ( var take in root.Child( "Takes" )?.ChildrenNamed( "Take" ) ?? [] )
		{
			var time = take.Child( "LocalTime" ) ?? take.Child( "ReferenceTime" );
			var start = time?.Double( 0 ) ?? 0;
			var stop = time?.Double( 1 ) ?? 0;
			scene.Takes.Add( new SourceSceneTake( take.String( 0 ), FrameCount( start, stop, frameRate ), frameRate ) );
		}
	}

	private static int FrameCount( double start, double stop, float frameRate )
	{
		var seconds = Math.Max( 0, stop - start ) / TicksPerSecond;
		return (int)Math.Round( seconds * frameRate ) + 1;
	}

	private static float FrameRate( Dictionary<string, FbxNode> settings )
	{
		return (int)Number( settings, "TimeMode", 0 ) switch
		{
			1 => 120f,
			2 => 100f,
			3 => 60f,
			4 => 50f,
			5 => 48f,
			6 or 7 => 30f,
			8 or 9 => 29.97f,
			10 => 25f,
			11 => 24f,
			12 => 1000f,
			13 => 23.976f,
			14 => Math.Max( 1f, (float)Number( settings, "CustomFrameRate", 30 ) ),
			15 => 96f,
			16 => 72f,
			17 => 59.94f,
			18 => 119.88f,
			_ => 30f,
		};
	}
}
