using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Sandbox.ModelDoc.Source.Blend;

using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

/// <summary>The modifiers simple enough to apply without Blender.</summary>
internal static class BlendModifiers
{
	private const int MirrorU = 1 << 1, MirrorV = 1 << 2, AxisX = 1 << 3, AxisY = 1 << 4, AxisZ = 1 << 5, MirrorGroups = 1 << 6, NoMerge = 1 << 7;
	private const int Bisect = (1 << 8) | (1 << 9) | (1 << 10);

	/// <summary>Mirrors a mesh across its own axes, welding the vertices that meet at the mirror.</summary>
	public static void Mirror( BlendSceneReader.MeshData data, BlendRef modifier, string meshName, List<string> warnings )
	{
		if ( modifier.Pointer( "mirror_ob" ) != 0 )
		{
			warnings.Add( $"'{meshName}' has a Mirror modifier that mirrors around another object, which isn't applied: apply it in Blender to import its result." );
			return;
		}

		var flags = modifier.Int( "flag" );
		if ( (flags & Bisect) != 0 )
			warnings.Add( $"'{meshName}' has a Mirror modifier with Bisect on; the mesh is mirrored without being cut." );

		var tolerance = modifier.Float( "tolerance", 0.001f );
		for ( var axis = 0; axis < 3; axis++ )
		{
			if ( (flags & (AxisX << axis)) != 0 )
				MirrorAxis( data, axis, (flags & NoMerge) == 0 ? tolerance : -1, (flags & MirrorU) != 0, (flags & MirrorV) != 0, (flags & MirrorGroups) != 0 );
		}

		// Custom normals are stored against the unmirrored shape
		data.EncodedNormals = null;
		data.FreeCornerNormals = null;
	}

	private static void MirrorAxis( BlendSceneReader.MeshData data, int axis, float tolerance, bool flipU, bool flipV, bool flipGroups )
	{
		static Vector3 Flip( Vector3 v, int axis ) => axis switch { 0 => new Vector3( -v.X, v.Y, v.Z ), 1 => new Vector3( v.X, -v.Y, v.Z ), _ => new Vector3( v.X, v.Y, -v.Z ) };
		static float Component( Vector3 v, int axis ) => axis switch { 0 => v.X, 1 => v.Y, _ => v.Z };

		var vertexCount = data.Positions.Length;

		// A vertex closer to its reflection than the merge distance is welded with it, on the mirror
		var mirrored = new int[vertexCount];
		var added = 0;
		for ( var vertex = 0; vertex < vertexCount; vertex++ )
		{
			var welded = tolerance >= 0 && MathF.Abs( Component( data.Positions[vertex], axis ) ) * 2 < tolerance;
			mirrored[vertex] = welded ? vertex : vertexCount + added++;
		}

		Vector3[] MirrorPositions( Vector3[] positions )
		{
			var result = new Vector3[vertexCount + added];
			for ( var vertex = 0; vertex < vertexCount; vertex++ )
			{
				var position = positions[vertex];
				if ( mirrored[vertex] == vertex )
				{
					// Onto the mirror itself
					position -= (position - Flip( position, axis )) / 2;
					result[vertex] = position;
				}
				else
				{
					result[vertex] = position;
					result[mirrored[vertex]] = Flip( position, axis );
				}
			}

			return result;
		}

		data.Positions = MirrorPositions( data.Positions );
		for ( var index = 0; index < data.Keys.Count; index++ )
			data.Keys[index] = (data.Keys[index].Name, MirrorPositions( data.Keys[index].Positions ), data.Keys[index].Relative);

		// Weights follow their vertex, swapping left and right groups
		if ( data.Weights is not null )
		{
			int[] swap = null;
			if ( flipGroups )
			{
				var byName = data.GroupNames.Select( ( name, index ) => (name, index) ).GroupBy( x => x.name ).ToDictionary( x => x.Key, x => x.First().index, StringComparer.Ordinal );
				swap = data.GroupNames.Select( ( name, index ) => byName.TryGetValue( FlipSide( name ), out var other ) ? other : index ).ToArray();
			}

			var weights = new (int Group, float Weight)[vertexCount + added][];
			for ( var vertex = 0; vertex < vertexCount; vertex++ )
			{
				weights[vertex] = data.Weights[vertex];
				if ( mirrored[vertex] != vertex )
					weights[mirrored[vertex]] = swap is null ? data.Weights[vertex] : data.Weights[vertex]?.Select( x => ((uint)x.Group < (uint)swap.Length ? swap[x.Group] : x.Group, x.Weight) ).ToArray();
			}

			data.Weights = weights;
		}

		// Faces again, the other way round so they still face out
		var cornerCount = data.CornerVertices.Length;
		var faceCount = data.FaceOffsets.Length - 1;
		var source = new int[cornerCount]; // the corner each mirrored corner copies
		for ( var face = 0; face < faceCount; face++ )
		{
			var start = data.FaceOffsets[face];
			var end = data.FaceOffsets[face + 1];
			if ( end > start )
				source[start] = start;

			for ( var corner = start + 1; corner < end; corner++ )
				source[corner] = end - (corner - start);
		}

		T[] Corners<T>( T[] values, Func<T, T> change = null )
		{
			if ( values is null )
				return null;

			var result = new T[cornerCount * 2];
			Array.Copy( values, result, cornerCount );
			for ( var corner = 0; corner < cornerCount; corner++ )
				result[cornerCount + corner] = change is null ? values[source[corner]] : change( values[source[corner]] );

			return result;
		}

		T[] Faces<T>( T[] values )
		{
			if ( values is null )
				return null;

			var result = new T[faceCount * 2];
			Array.Copy( values, result, faceCount );
			Array.Copy( values, 0, result, faceCount, faceCount );
			return result;
		}

		foreach ( var key in data.SharpEdges.ToArray() )
			data.SharpEdges.Add( BlendSceneReader.EdgeKey( mirrored[(int)(key >> 32)], mirrored[(int)(key & 0xFFFFFFFF)] ) );

		data.CornerVertices = Corners( data.CornerVertices, x => mirrored[x] );
		data.CornerColors = Corners( data.CornerColors );
		for ( var index = 0; index < data.UvLayers.Count; index++ )
		{
			var (name, corners) = data.UvLayers[index];
			data.UvLayers[index] = (name, Corners( corners, uv => new Vector2( flipU ? 1 - uv.X : uv.X, flipV ? 1 - uv.Y : uv.Y ) ));
		}

		var offsets = new int[faceCount * 2 + 1];
		Array.Copy( data.FaceOffsets, offsets, faceCount + 1 );
		for ( var face = 0; face < faceCount; face++ )
			offsets[faceCount + face + 1] = cornerCount + data.FaceOffsets[face + 1];

		data.FaceOffsets = offsets;
		data.FaceMaterials = Faces( data.FaceMaterials );
		data.SharpFaces = Faces( data.SharpFaces );
	}

	/// <summary>The name of the group on the other side, the way Blender pairs them: "arm.L" and "arm.R", "LeftHand" and "RightHand".</summary>
	internal static string FlipSide( string name )
	{
		if ( name.Length < 3 )
			return name;

		// A trailing number (".001") stays where it is
		var number = "";
		var body = name;
		var dot = body.LastIndexOf( '.' );
		if ( dot > 0 && dot < body.Length - 1 && body.AsSpan( dot + 1 ).IndexOfAnyExceptInRange( '0', '9' ) < 0 )
		{
			number = body[dot..];
			body = body[..dot];
		}

		static bool Separator( char c ) => c is '.' or '_' or '-' or ' ';
		static char Other( char c ) => c switch { 'l' => 'r', 'r' => 'l', 'L' => 'R', 'R' => 'L', _ => c };

		if ( body.Length >= 2 && Separator( body[^2] ) && Other( body[^1] ) != body[^1] )
			return body[..^1] + Other( body[^1] ) + number;

		if ( body.Length >= 2 && Separator( body[1] ) && Other( body[0] ) != body[0] )
			return Other( body[0] ) + body[1..] + number;

		(string From, string To)[] words = [("Left", "Right"), ("Right", "Left"), ("left", "right"), ("right", "left"), ("LEFT", "RIGHT"), ("RIGHT", "LEFT")];
		foreach ( var (from, to) in words )
		{
			if ( body.StartsWith( from, StringComparison.Ordinal ) )
				return to + body[from.Length..] + number;

			if ( body.EndsWith( from, StringComparison.Ordinal ) )
				return body[..^from.Length] + to + number;
		}

		return name;
	}
}
