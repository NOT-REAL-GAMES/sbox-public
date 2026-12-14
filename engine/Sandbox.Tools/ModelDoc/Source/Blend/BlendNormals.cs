using System;
using System.Collections.Generic;
using System.Numerics;

namespace Sandbox.ModelDoc.Source.Blend;

using Vector3 = System.Numerics.Vector3;

/// <summary>
/// The normals Blender shows for a mesh: smooth across each fan of faces around a vertex that no sharp edge or flat
/// face breaks, with the mesh's custom normals decoded against them the way Blender stores them.
/// </summary>
internal static class BlendNormals
{
	private const float TrigThreshold = 1f - 1e-4f;

	private static float SafeAcos( float value ) => value <= -1 ? MathF.PI : value >= 1 ? 0 : MathF.Acos( value );

	public static Vector3[] FaceNormals( Vector3[] positions, int[] cornerVertices, int[] faceOffsets )
	{
		var normals = new Vector3[faceOffsets.Length - 1];
		for ( var face = 0; face < normals.Length; face++ )
		{
			// Newell's method, as Blender does for any polygon
			var normal = Vector3.Zero;
			var start = faceOffsets[face];
			var end = faceOffsets[face + 1];
			if ( end - start < 3 )
			{
				normals[face] = Vector3.UnitZ;
				continue;
			}

			var previous = positions[cornerVertices[end - 1]];
			for ( var corner = start; corner < end; corner++ )
			{
				var current = positions[cornerVertices[corner]];
				normal.X += (previous.Y - current.Y) * (previous.Z + current.Z);
				normal.Y += (previous.Z - current.Z) * (previous.X + current.X);
				normal.Z += (previous.X - current.X) * (previous.Y + current.Y);
				previous = current;
			}

			var length = normal.Length();
			normals[face] = length > 1e-35f ? normal / length : Vector3.UnitZ;
		}

		return normals;
	}

	/// <summary>Marks the edges whose two faces meet at more than <paramref name="angle"/> (Auto Smooth before 4.1).</summary>
	public static void MarkSharpByAngle( Vector3[] positions, int[] cornerVertices, int[] faceOffsets, bool[] sharpFaces, HashSet<ulong> sharpEdges, float angle )
	{
		if ( angle >= MathF.PI )
			return;

		var faceNormals = FaceNormals( positions, cornerVertices, faceOffsets );
		var cosine = MathF.Cos( angle );
		var first = new Dictionary<ulong, int>( BlendSceneReader.EdgeKeyComparer.Instance );
		for ( var face = 0; face < faceNormals.Length; face++ )
		{
			var start = faceOffsets[face];
			var end = faceOffsets[face + 1];
			for ( var corner = start; corner < end; corner++ )
			{
				var next = corner + 1 == end ? start : corner + 1;
				var key = BlendSceneReader.EdgeKey( cornerVertices[corner], cornerVertices[next] );
				if ( !first.TryAdd( key, face ) && Vector3.Dot( faceNormals[first[key]], faceNormals[face] ) <= cosine )
					sharpEdges.Add( key );
			}
		}
	}

	/// <summary>
	/// The "Smooth by Angle" modifier: every face shades smooth, and an edge is sharp where it was marked sharp, where
	/// one of its faces was flat, or where its faces meet at more than <paramref name="angle"/>.
	/// </summary>
	public static void SmoothByAngle( Vector3[] positions, int[] cornerVertices, int[] faceOffsets, bool[] sharpFaces, HashSet<ulong> sharpEdges, float angle )
	{
		for ( var face = 0; face < sharpFaces.Length; face++ )
		{
			if ( !sharpFaces[face] )
				continue;

			var start = faceOffsets[face];
			var end = faceOffsets[face + 1];
			for ( var corner = start; corner < end; corner++ )
				sharpEdges.Add( BlendSceneReader.EdgeKey( cornerVertices[corner], cornerVertices[corner + 1 == end ? start : corner + 1] ) );

			sharpFaces[face] = false;
		}

		MarkSharpByAngle( positions, cornerVertices, faceOffsets, sharpFaces, sharpEdges, angle );
	}

	/// <summary>
	/// A normal per face corner, as Blender computes them. Custom normals come either as Blender stores them (encoded,
	/// two shorts per corner) or as plain vectors per corner (free); both may be null.
	/// </summary>
	public static Vector3[] CornerNormals( Vector3[] positions, int[] cornerVertices, int[] faceOffsets, bool[] sharpFaces, HashSet<ulong> sharpEdges, short[] encoded, Vector3[] free )
	{
		var cornerCount = cornerVertices.Length;
		var faceCount = faceOffsets.Length - 1;
		var normals = new Vector3[cornerCount];

		if ( free is not null && free.Length >= cornerCount )
		{
			for ( var corner = 0; corner < cornerCount; corner++ )
				normals[corner] = free[corner].LengthSquared() > 1e-20f ? Vector3.Normalize( free[corner] ) : Vector3.UnitZ;

			return normals;
		}

		if ( encoded is not null && encoded.Length < cornerCount * 2 )
			encoded = null;

		var faceNormals = FaceNormals( positions, cornerVertices, faceOffsets );

		// Each corner's edge runs from its vertex to the next corner's. An edge is smooth when exactly two smooth
		// faces share it, running opposite ways along it, and it isn't marked sharp.
		var cornerFace = new int[cornerCount];
		var cornerEdge = new int[cornerCount];
		var edgeIds = new Dictionary<ulong, int>( cornerCount, BlendSceneReader.EdgeKeyComparer.Instance );
		var edgeFirst = new List<int>( cornerCount / 2 + 1 );
		var edgeSecond = new List<int>( cornerCount / 2 + 1 ); // -1 open, -2 sharp
		for ( var face = 0; face < faceCount; face++ )
		{
			var start = faceOffsets[face];
			var end = faceOffsets[face + 1];
			for ( var corner = start; corner < end; corner++ )
			{
				cornerFace[corner] = face;
				var next = corner + 1 == end ? start : corner + 1;
				var key = BlendSceneReader.EdgeKey( cornerVertices[corner], cornerVertices[next] );
				if ( !edgeIds.TryGetValue( key, out var edge ) )
				{
					edge = edgeFirst.Count;
					edgeIds[key] = edge;
					edgeFirst.Add( corner );
					edgeSecond.Add( sharpFaces[face] || sharpEdges.Contains( key ) ? -2 : -1 );
				}
				else if ( edgeSecond[edge] == -1 )
				{
					var other = edgeFirst[edge];
					edgeSecond[edge] = sharpFaces[face] || cornerVertices[other] == cornerVertices[corner] ? -2 : corner;
				}
				else
				{
					edgeSecond[edge] = -2; // sharp already, or a third face
				}

				cornerEdge[corner] = edge;
			}
		}

		bool Sharp( int edge ) => edgeSecond[edge] < 0;
		int Previous( int corner ) { var face = cornerFace[corner]; return corner == faceOffsets[face] ? faceOffsets[face + 1] - 1 : corner - 1; }
		int Next( int corner ) { var face = cornerFace[corner]; return corner + 1 == faceOffsets[face + 1] ? faceOffsets[face] : corner + 1; }

		var done = new bool[cornerCount];
		var fan = new List<int>( 16 );
		var edgeVectors = new List<Vector3>( 16 );

		void Single( int corner )
		{
			var normal = faceNormals[cornerFace[corner]];
			if ( encoded is not null )
			{
				var pivot = positions[cornerVertices[corner]];
				var toNext = SafeNormalize( positions[cornerVertices[Next( corner )]] - pivot );
				var toPrevious = SafeNormalize( positions[cornerVertices[Previous( corner )]] - pivot );
				var space = new Space( normal, toNext, toPrevious, null );
				normal = space.Decode( encoded[corner * 2], encoded[corner * 2 + 1] );
			}

			normals[corner] = normal;
			done[corner] = true;
		}

		void Fan( int startCorner )
		{
			var pivotVertex = cornerVertices[startCorner];
			var pivot = positions[pivotVertex];
			var originalEdge = cornerEdge[startCorner];
			var origin = SafeNormalize( positions[cornerVertices[Next( startCorner )]] - pivot );
			var previousVector = origin;
			var currentVector = origin;

			var fanEdgeCorner = Previous( startCorner ); // the corner whose edge the fan is crossing
			var fanCorner = startCorner; // the fan's corner at the pivot
			var normal = Vector3.Zero;
			fan.Clear();
			edgeVectors.Clear();
			edgeVectors.Add( origin );

			for ( var guard = 0; guard < 1 << 16; guard++ )
			{
				var edge = cornerEdge[fanEdgeCorner];
				var otherVertex = cornerVertices[fanEdgeCorner] == pivotVertex ? cornerVertices[Next( fanEdgeCorner )] : cornerVertices[fanEdgeCorner];
				currentVector = SafeNormalize( positions[otherVertex] - pivot );

				// Each face counts by the angle it takes up at the vertex
				normal += faceNormals[cornerFace[fanCorner]] * SafeAcos( Vector3.Dot( currentVector, previousVector ) );
				fan.Add( fanCorner );
				if ( edge != originalEdge )
					edgeVectors.Add( currentVector );

				if ( Sharp( edge ) || edge == originalEdge )
					break;

				previousVector = currentVector;

				// Cross the edge into the next face around the vertex
				var across = edgeFirst[edge] == fanEdgeCorner ? edgeSecond[edge] : edgeFirst[edge];
				var originalVertex = cornerVertices[fanEdgeCorner];
				var acrossVertex = cornerVertices[across];
				if ( (originalVertex == acrossVertex && originalVertex == pivotVertex) || (originalVertex != acrossVertex && originalVertex != pivotVertex) )
				{
					fanCorner = across;
					fanEdgeCorner = Previous( across );
				}
				else
				{
					fanEdgeCorner = Next( across );
					fanCorner = fanEdgeCorner;
				}
			}

			// Faces that cancel out leave nothing to normalise
			var length = normal.Length();
			normal = length > 0 ? normal / length : Vector3.Zero;

			if ( encoded is not null && length > 0 )
			{
				// A fan shares one custom normal: the average of what its corners hold
				int alpha = 0, beta = 0;
				foreach ( var corner in fan )
				{
					alpha += encoded[corner * 2];
					beta += encoded[corner * 2 + 1];
				}

				alpha /= fan.Count;
				beta /= fan.Count;
				var space = new Space( normal, origin, currentVector, edgeVectors );
				normal = space.Decode( (short)alpha, (short)beta );
			}

			foreach ( var corner in fan )
			{
				normals[corner] = normal == Vector3.Zero ? faceNormals[cornerFace[corner]] : normal;
				done[corner] = true;
			}
		}

		// Fans that sharp edges bound start at the corner whose own edge is the sharp one
		for ( var corner = 0; corner < cornerCount; corner++ )
		{
			if ( !Sharp( cornerEdge[corner] ) )
				continue;

			if ( Sharp( cornerEdge[Previous( corner )] ) )
				Single( corner );
			else
				Fan( corner );
		}

		// What's left are fans that go all the way round their vertex
		for ( var corner = 0; corner < cornerCount; corner++ )
		{
			if ( !done[corner] )
				Fan( corner );
		}

		return normals;
	}

	private static Vector3 SafeNormalize( Vector3 vector )
	{
		var length = vector.Length();
		return length > 1e-35f ? vector / length : Vector3.Zero;
	}

	/// <summary>The frame a custom normal is stored in (Blender's "lnor space"): two angles from the corner's own normal.</summary>
	private readonly struct Space
	{
		private readonly Vector3 _normal;
		private readonly Vector3 _reference;
		private readonly Vector3 _ortho;
		private readonly float _alpha;
		private readonly float _beta;

		public Space( Vector3 normal, Vector3 reference, Vector3 other, List<Vector3> edgeVectors )
		{
			_normal = normal;
			_reference = default;
			_ortho = default;
			_alpha = 0;
			_beta = 0;

			var referenceDot = Vector3.Dot( reference, normal );
			var otherDot = Vector3.Dot( other, normal );
			if ( MathF.Abs( referenceDot ) >= TrigThreshold || MathF.Abs( otherDot ) >= TrigThreshold )
				return;

			if ( edgeVectors is { Count: > 0 } )
			{
				var sum = 0f;
				foreach ( var vector in edgeVectors )
					sum += SafeAcos( Vector3.Dot( vector, normal ) );

				_alpha = sum / edgeVectors.Count;
			}
			else
			{
				_alpha = (SafeAcos( referenceDot ) + SafeAcos( otherDot ) ) / 2;
			}

			_reference = SafeNormalize( reference - normal * referenceDot );
			_ortho = SafeNormalize( Vector3.Cross( normal, _reference ) );

			var projected = SafeNormalize( other - normal * otherDot );
			var dot = Vector3.Dot( _reference, projected );
			if ( dot < TrigThreshold )
			{
				var beta = SafeAcos( dot );
				_beta = Vector3.Dot( _ortho, projected ) < 0 ? MathF.Tau - beta : beta;
			}
			else
			{
				_beta = MathF.Tau;
			}
		}

		public Vector3 Decode( short first, short second )
		{
			if ( first == 0 || _alpha == 0 || _beta == 0 )
				return _normal;

			var alphaFactor = first / 32767f;
			var alpha = (alphaFactor > 0 ? _alpha : MathF.Tau - _alpha) * alphaFactor;
			var betaFactor = second / 32767f;

			var result = _normal * MathF.Cos( alpha );
			if ( betaFactor == 0 )
				return result + _reference * MathF.Sin( alpha );

			var sine = MathF.Sin( alpha );
			var beta = (betaFactor > 0 ? _beta : MathF.Tau - _beta) * betaFactor;
			return result + _reference * (sine * MathF.Cos( beta )) + _ortho * (sine * MathF.Sin( beta ));
		}
	}
}
