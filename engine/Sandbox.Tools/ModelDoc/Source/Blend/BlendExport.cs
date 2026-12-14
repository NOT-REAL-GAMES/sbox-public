using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Sandbox.ModelDoc.Source.Blend;

using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;

/// <summary>
/// Turns what was read from a Blender file into what the engine takes: DMX for the model compiler (which doesn't
/// read Blender files), and the outline ModelDoc shows of a source file.
/// </summary>
internal static class BlendExport
{
	/// <summary>Engine units (inches) in a metre.</summary>
	public const float UnitsPerMetre = 39.3700787f;

	/// <summary>Blender is Z up with a character facing -Y, in metres; the engine is Z up facing +X, in inches.</summary>
	public static Vector3 Point( Vector3 point, float scale ) => new( -point.Y * scale, point.X * scale, point.Z * scale );

	public static Vector3 Direction( Vector3 direction ) => new( -direction.Y, direction.X, direction.Z );

	public static float Scale( BlendScene scene ) => scene.UnitScale * UnitsPerMetre;

	private static (Quaternion Rotation, Vector3 Position) Rigid( Matrix4x4 world, float scale )
	{
		static Vector3 Unit( Vector3 v, Vector3 fallback ) => v.LengthSquared() > 1e-20f ? Vector3.Normalize( v ) : fallback;

		// Rows are the bone's axes; a bone carries no scale to the engine
		var x = Unit( Direction( new Vector3( world.M11, world.M12, world.M13 ) ), Vector3.UnitX );
		var y = Unit( Direction( new Vector3( world.M21, world.M22, world.M23 ) ), Vector3.UnitY );
		var z = Vector3.Cross( x, y );
		z = Unit( z, Vector3.UnitZ );
		y = Vector3.Cross( z, x );

		var rotation = Quaternion.CreateFromRotationMatrix( new Matrix4x4( x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1 ) );
		return (Quaternion.Normalize( rotation ), Point( world.Translation, scale ));
	}

	/// <summary>Each bone's transform relative to its parent, in engine space.</summary>
	public static (Quaternion Rotation, Vector3 Position)[] LocalTransforms( BlendScene scene, Matrix4x4[] worlds )
	{
		var scale = Scale( scene );
		var world = new (Quaternion Rotation, Vector3 Position)[scene.Bones.Count];
		var local = new (Quaternion Rotation, Vector3 Position)[scene.Bones.Count];
		for ( var index = 0; index < world.Length; index++ )
		{
			world[index] = Rigid( worlds?[index] ?? scene.Bones[index].World, scale );
			var parent = scene.Bones[index].Parent;
			if ( parent < 0 )
			{
				local[index] = world[index];
				continue;
			}

			var inverse = Quaternion.Conjugate( world[parent].Rotation );
			local[index] = (Quaternion.Normalize( inverse * world[index].Rotation ), Vector3.Transform( world[index].Position - world[parent].Position, inverse ));
		}

		return local;
	}

	private static DmxElement Element( string type, string name, params (string Name, object Value)[] attributes )
	{
		var element = new DmxElement { Type = type, Name = name };
		foreach ( var (attribute, value) in attributes )
			element.Attributes[attribute] = value;

		return element;
	}

	private static DmxElement Transform( string name, Quaternion rotation, Vector3 position ) =>
		Element( "DmeTransform", name, ("position", position), ("orientation", rotation) );

	private sealed class Skeleton
	{
		public DmxElement Model;
		public List<DmxElement> Children = new();
		public List<DmxElement> JointList = new();
		public List<DmxElement> BaseTransforms = new();
		public DmxElement[] JointTransforms;
	}

	private static Skeleton BuildSkeleton( BlendScene scene, string name )
	{
		var skeleton = new Skeleton { JointTransforms = new DmxElement[scene.Bones.Count] };
		skeleton.Model = Element( "DmeModel", name );
		skeleton.JointList.Add( skeleton.Model ); // joint 0 is the model itself

		var local = LocalTransforms( scene, null );
		var joints = new DmxElement[scene.Bones.Count];
		var children = new List<DmxElement>[scene.Bones.Count];
		for ( var index = 0; index < joints.Length; index++ )
		{
			var bone = scene.Bones[index];
			children[index] = new List<DmxElement>();
			skeleton.JointTransforms[index] = Transform( bone.Name, local[index].Rotation, local[index].Position );
			joints[index] = Element( "DmeJoint", bone.Name, ("transform", skeleton.JointTransforms[index]), ("children", children[index]) );
			skeleton.JointList.Add( joints[index] );
			skeleton.BaseTransforms.Add( Transform( bone.Name, local[index].Rotation, local[index].Position ) );

			if ( bone.Parent >= 0 )
				children[bone.Parent].Add( joints[index] );
			else
				skeleton.Children.Add( joints[index] );
		}

		return skeleton;
	}

	private static void FinishSkeleton( Skeleton skeleton )
	{
		var model = skeleton.Model;
		model.Attributes["children"] = skeleton.Children;
		model.Attributes["baseStates"] = new List<DmxElement> { Element( "DmeTransformList", "base", ("transforms", skeleton.BaseTransforms) ) };

		// Z up; the data is already in the engine's axes
		model.Attributes["axisSystem"] = Element( "DmeAxisSystem", "axisSystem", ("upAxis", 3), ("forwardParity", 1), ("coordSys", 0) );
		model.Attributes["transform"] = Transform( "", Quaternion.Identity, Vector3.Zero );
		model.Attributes["jointList"] = skeleton.JointList;
	}

	// The compiler turns anything else in a mesh's name into an underscore, and then can't tell "Cube.001" from "Cube_001"
	private static string MeshName( string name, HashSet<string> used )
	{
		var plain = new string( name.Select( x => char.IsAsciiLetterOrDigit( x ) || x == '_' ? x : '_' ).ToArray() );
		if ( plain.Length == 0 )
			plain = "mesh";

		var unique = plain;
		for ( var suffix = 2; !used.Add( unique ); suffix++ )
			unique = $"{plain}_{suffix}";

		return unique;
	}

	/// <summary>
	/// The file's meshes, skeleton and shape keys as a DMX model. materialName gives what a face set calls its
	/// material: the path the model looks its material up by.
	/// </summary>
	public static byte[] Model( BlendScene scene, string name, Func<BlendMaterial, string> materialName )
	{
		var scale = Scale( scene );
		var skeleton = BuildSkeleton( scene, name );
		var morphTargets = new List<DmxElement>();
		var morphNames = new List<string>();

		var meshNames = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var mesh in scene.Meshes )
		{
			var meshName = MeshName( mesh.Name, meshNames );
			var cornerCount = mesh.CornerVertices.Length;
			var format = new List<string> { "position$0", "normal$0" };
			var data = Element( "DmeVertexData", "bind" );
			data.Attributes["vertexFormat"] = null; // placed first, filled in below
			data.Attributes["flipVCoordinates"] = true;

			// In a model with bones every vertex needs a joint: a mesh that isn't skinned holds on to the model itself
			var weightList = mesh.Weights;
			var jointOffset = 1; // joint 0 is the model
			if ( weightList is null && scene.Bones.Count > 0 )
			{
				weightList = new (int, float)[mesh.Positions.Length][];
				Array.Fill( weightList, [(0, 1f)] );
				jointOffset = 0;
			}

			var influences = weightList is null ? 0 : Math.Max( 1, weightList.Max( x => x.Length ) );
			data.Attributes["jointCount"] = influences;
			data.Attributes["position$0"] = mesh.Positions.Select( x => Point( x, scale ) ).ToArray();
			data.Attributes["position$0Indices"] = mesh.CornerVertices;

			if ( mesh.UvLayers.Count > 0 )
			{
				format.Add( "texcoord$0" );
				var (values, indices) = Deduplicate( mesh.UvLayers[0].Corners, cornerCount );
				data.Attributes["texcoord$0"] = values;
				data.Attributes["texcoord$0Indices"] = indices;
			}

			if ( influences > 0 )
			{
				format.Add( "blendweights$0" );
				format.Add( "blendindices$0" );
				var weights = new float[mesh.Positions.Length * influences];
				var bones = new int[weights.Length];
				for ( var vertex = 0; vertex < mesh.Positions.Length; vertex++ )
				{
					var list = weightList[vertex];
					for ( var index = 0; index < list.Length; index++ )
					{
						weights[vertex * influences + index] = list[index].Weight;
						bones[vertex * influences + index] = list[index].Bone + jointOffset;
					}
				}

				data.Attributes["blendweights$0"] = weights;
				data.Attributes["blendindices$0"] = bones;
			}

			{
				var (values, indices) = Deduplicate( mesh.CornerNormals.Select( Direction ).ToArray(), cornerCount );
				data.Attributes["normal$0"] = values;
				data.Attributes["normal$0Indices"] = indices;
			}

			data.Attributes["vertexFormat"] = format.ToArray();

			// One face set per material: corner numbers, each face closed by -1
			var faceSets = new List<DmxElement>();
			foreach ( var group in Enumerable.Range( 0, mesh.FaceCount ).GroupBy( x => mesh.FaceMaterials[x] ).OrderBy( x => x.Key ) )
			{
				var faces = new List<int>();
				foreach ( var face in group )
				{
					var start = mesh.FaceOffsets[face];
					var end = mesh.FaceOffsets[face + 1];
					if ( end - start < 3 )
						continue;

					for ( var corner = start; corner < end; corner++ )
						faces.Add( corner );

					faces.Add( -1 );
				}

				if ( faces.Count == 0 )
					continue;

				var material = group.Key >= 0 ? materialName( scene.Materials[group.Key] ) : "materials/default";
				faceSets.Add( Element( "DmeFaceSet", material, ("material", Element( "DmeMaterial", material, ("mtlName", material) )), ("faces", faces.ToArray()) ) );
			}

			var shape = Element( "DmeMesh", meshName, ("visible", true), ("bindState", data), ("currentState", data),
				("baseStates", new List<DmxElement> { data }), ("faceSets", faceSets) );

			if ( mesh.ShapeKeys.Count > 0 )
			{
				var deltas = new List<DmxElement>();
				foreach ( var key in mesh.ShapeKeys )
				{
					var moved = Enumerable.Range( 0, key.Deltas.Length ).Where( x => key.Deltas[x].LengthSquared() > 1e-14f ).ToArray();
					deltas.Add( Element( "DmeVertexDeltaData", key.Name,
						("vertexFormat", new[] { "position$0" }),
						("position$0", moved.Select( x => Direction( key.Deltas[x] ) * scale ).ToArray()),
						("position$0Indices", moved) ) );

					if ( !morphNames.Contains( key.Name ) )
						morphNames.Add( key.Name );
				}

				shape.Attributes["deltaStates"] = deltas;
				shape.Attributes["deltaStateWeights"] = new Vector2[deltas.Count];
				shape.Attributes["deltaStateWeightsLagged"] = new Vector2[deltas.Count];
				morphTargets.Add( shape );
			}

			var dagTransform = Transform( meshName, Quaternion.Identity, Vector3.Zero );
			var dag = Element( "DmeDag", meshName, ("shape", shape), ("transform", dagTransform) );
			skeleton.Children.Add( dag );
			skeleton.JointList.Add( dag );
			skeleton.BaseTransforms.Add( Transform( meshName, Quaternion.Identity, Vector3.Zero ) );
		}

		FinishSkeleton( skeleton );
		var root = Element( "DmElement", name, ("skeleton", skeleton.Model), ("model", skeleton.Model) );

		if ( morphTargets.Count > 0 )
		{
			var controls = morphNames.Select( x => Element( "DmeCombinationInputControl", x,
				("rawControlNames", new[] { x }), ("stereo", false), ("eyelid", false), ("flexMax", 1f), ("flexMin", 0f), ("wrinkleScales", new[] { 0f }) ) ).ToList();

			var values = Enumerable.Repeat( new Vector3( 0, 0, 0.5f ), controls.Count ).ToArray();
			root.Attributes["combinationOperator"] = Element( "DmeCombinationOperator", "combinationOperator",
				("controls", controls), ("controlValues", values), ("controlValuesLagged", values.ToArray()),
				("usesLaggedValues", false), ("dominators", new List<DmxElement>()), ("targets", morphTargets) );
		}

		return DmxWriter.Write( root, "model", 22 );
	}

	/// <summary>One action as a DMX animation of the file's skeleton.</summary>
	public static byte[] Animation( BlendScene scene, BlendAction action )
	{
		var skeleton = BuildSkeleton( scene, action.Name );
		FinishSkeleton( skeleton );

		var frameCount = action.Frames.Length;
		var rate = action.FrameRate > 0 ? action.FrameRate : 24;
		var times = Enumerable.Range( 0, frameCount ).Select( x => new DmxSceneReader.DmxTime( x / (double)rate ) ).ToArray();
		var positions = new Vector3[scene.Bones.Count][];
		var rotations = new Quaternion[scene.Bones.Count][];
		for ( var bone = 0; bone < scene.Bones.Count; bone++ )
		{
			positions[bone] = new Vector3[frameCount];
			rotations[bone] = new Quaternion[frameCount];
		}

		for ( var frame = 0; frame < frameCount; frame++ )
		{
			var local = LocalTransforms( scene, action.Frames[frame] );
			for ( var bone = 0; bone < local.Length; bone++ )
			{
				var rotation = local[bone].Rotation;

				// Keep each rotation on the same side as the one before it, so nothing blends the long way round
				if ( frame > 0 && Quaternion.Dot( rotations[bone][frame - 1], rotation ) < 0 )
					rotation = Quaternion.Negate( rotation );

				positions[bone][frame] = local[bone].Position;
				rotations[bone][frame] = rotation;
			}
		}

		var channels = new List<DmxElement>();
		for ( var bone = 0; bone < scene.Bones.Count; bone++ )
		{
			var name = scene.Bones[bone].Name;
			var target = skeleton.JointTransforms[bone];
			channels.Add( Element( "DmeChannel", name + "_p", ("toAttribute", "position"), ("toElement", target), ("mode", 1),
				("log", Element( "DmeVector3Log", "Vector3 log", ("layers", new List<DmxElement> {
					Element( "DmeVector3LogLayer", "Vector3 log", ("times", times), ("values", positions[bone]) ) }) )) ) );
			channels.Add( Element( "DmeChannel", name + "_o", ("toAttribute", "orientation"), ("toElement", target), ("mode", 1),
				("log", Element( "DmeQuaternionLog", "Quaternion log", ("layers", new List<DmxElement> {
					Element( "DmeQuaternionLogLayer", "Quaternion log", ("times", times), ("values", rotations[bone]) ) }) )) ) );
		}

		var clip = Element( "DmeChannelsClip", action.Name,
			("timeFrame", Element( "DmeTimeFrame", "timeframe", ("duration", new DmxSceneReader.DmxTime( Math.Max( 0, frameCount - 1 ) / (double)rate )), ("scale", 1f) )),
			("frameRate", rate),
			("channels", channels) );

		var root = Element( "DmElement", action.Name, ("skeleton", skeleton.Model),
			("animationList", Element( "DmeAnimationList", action.Name, ("animations", new List<DmxElement> { clip }) )) );

		return DmxWriter.Write( root, "model", 22 );
	}

	private static (T[] Values, int[] Indices) Deduplicate<T>( T[] corners, int cornerCount ) where T : struct
	{
		var values = new List<T>();
		var lookup = new Dictionary<T, int>();
		var indices = new int[cornerCount];
		for ( var corner = 0; corner < cornerCount; corner++ )
		{
			var value = corner < corners.Length ? corners[corner] : default;
			if ( !lookup.TryGetValue( value, out var index ) )
			{
				index = values.Count;
				lookup[value] = index;
				values.Add( value );
			}

			indices[corner] = index;
		}

		return (values.ToArray(), indices);
	}

	/// <summary>What ModelDoc shows of the file: mesh names, streams, skeleton, morphs, takes, material slots and preview triangles.</summary>
	public static SourceScene ToSourceScene( BlendScene scene, Func<BlendMaterial, string> materialName )
	{
		var result = new SourceScene();
		var scale = Scale( scene );
		foreach ( var mesh in scene.Meshes )
		{
			var indices = new List<uint>();
			for ( var face = 0; face < mesh.FaceCount; face++ )
			{
				var start = mesh.FaceOffsets[face];
				for ( var corner = start + 1; corner + 1 < mesh.FaceOffsets[face + 1]; corner++ )
				{
					indices.Add( (uint)mesh.CornerVertices[start] );
					indices.Add( (uint)mesh.CornerVertices[corner] );
					indices.Add( (uint)mesh.CornerVertices[corner + 1] );
				}
			}

			var converted = new SourceSceneMesh { Name = mesh.Name, Positions = mesh.Positions.Select( x => Point( x, scale ) ).ToArray(), Indices = indices.ToArray() };
			converted.Streams.AddRange( ["position$0", "normal$0"] );
			if ( mesh.UvLayers.Count > 0 )
				converted.Streams.Add( "texcoord$0" );

			if ( mesh.Weights is not null )
				converted.Streams.AddRange( ["blendindices$0", "blendweights$0"] );

			result.Meshes.Add( converted );

			foreach ( var key in mesh.ShapeKeys )
			{
				if ( !result.MorphChannels.Contains( key.Name ) )
					result.MorphChannels.Add( key.Name );
			}
		}

		var local = LocalTransforms( scene, null );
		for ( var index = 0; index < scene.Bones.Count; index++ )
		{
			var bone = scene.Bones[index];
			result.Bones.Add( new SourceSceneBone( bone.Name, bone.Parent >= 0 ? scene.Bones[bone.Parent].Name : "", local[index].Position, local[index].Rotation ) );
		}

		foreach ( var material in scene.Materials )
			result.AddMaterial( materialName( material ) );

		foreach ( var action in scene.Actions )
			result.Takes.Add( new SourceSceneTake( action.Name, action.Frames.Length, action.FrameRate ) );

		return result;
	}
}
