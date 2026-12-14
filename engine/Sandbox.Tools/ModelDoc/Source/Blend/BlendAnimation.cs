using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Sandbox.ModelDoc.Source.Blend;

using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

internal sealed partial class BlendSceneReader
{
	/// <summary>One animated number: a pose bone's location X, its rotation W...</summary>
	private sealed class Curve
	{
		public string Bone;
		public string Property;
		public int Index;

		// Keyframes: time, value, the handles either side, and how the span after each is interpolated
		public float[] Times = [];
		public float[] Values = [];
		public float[] LeftTimes, LeftValues, RightTimes, RightValues;
		public byte[] Interpolation;

		public float Evaluate( float frame )
		{
			var count = Times.Length;
			if ( count == 0 )
				return 0;

			if ( frame <= Times[0] )
				return Values[0];

			if ( frame >= Times[count - 1] )
				return Values[count - 1];

			var low = 0;
			var high = count - 1;
			while ( high - low > 1 )
			{
				var middle = (low + high) / 2;
				if ( Times[middle] <= frame )
					low = middle;
				else
					high = middle;
			}

			var mode = Interpolation is null ? 1 : Interpolation[low];
			if ( mode == 0 )
				return Values[low];

			var span = Times[high] - Times[low];
			if ( span <= 0 )
				return Values[high];

			if ( mode != 2 || LeftTimes is null )
				return Values[low] + (Values[high] - Values[low]) * ((frame - Times[low]) / span);

			// Bezier. Handles that reach past the span are pulled back so time only runs forward.
			float x0 = Times[low], y0 = Values[low], x1 = RightTimes[low], y1 = RightValues[low];
			float x2 = LeftTimes[high], y2 = LeftValues[high], x3 = Times[high], y3 = Values[high];
			var first = MathF.Abs( x1 - x0 );
			var second = MathF.Abs( x3 - x2 );
			if ( first > span )
			{
				var factor = span / first;
				x1 = x0 + (x1 - x0) * factor;
				y1 = y0 + (y1 - y0) * factor;
			}

			if ( second > span )
			{
				var factor = span / second;
				x2 = x3 + (x2 - x3) * factor;
				y2 = y3 + (y2 - y3) * factor;
			}

			static float Bezier( float a, float b, float c, float d, float t )
			{
				var u = 1 - t;
				return u * u * u * a + 3 * u * u * t * b + 3 * u * t * t * c + t * t * t * d;
			}

			float from = 0, to = 1, parameter = 0.5f;
			for ( var step = 0; step < 40; step++ )
			{
				parameter = (from + to) / 2;
				if ( Bezier( x0, x1, x2, x3, parameter ) < frame )
					from = parameter;
				else
					to = parameter;
			}

			return Bezier( y0, y1, y2, y3, parameter );
		}
	}

	private ulong ReadPointer( int offset ) => _file.PointerSize == 8
		? BinaryPrimitives.ReadUInt64LittleEndian( _file.Data.AsSpan( offset ) )
		: BinaryPrimitives.ReadUInt32LittleEndian( _file.Data.AsSpan( offset ) );

	/// <summary>The structures an array of pointers leads to (4.4's layered actions are made of these).</summary>
	private IEnumerable<BlendRef> PointerArray( BlendRef owner, string field, string countField )
	{
		var block = owner.Target( field );
		if ( block is null )
			yield break;

		var count = Math.Min( owner.Int( countField ), block.Length / _file.PointerSize );
		for ( var index = 0; index < count; index++ )
		{
			var item = _file.RefTo( _file.Find( ReadPointer( block.Offset + index * _file.PointerSize ), owner.Group ) );
			if ( item.IsValid )
				yield return item;
		}
	}

	private List<List<BlendRef>> ActionCurveSets( BlendRef action )
	{
		var sets = new List<List<BlendRef>>();

		// 4.4 and later: layers of strips, each strip's keyframes in a bag per slot (what the action animates)
		var keyframeData = PointerArray( action, "strip_keyframe_data_array", "strip_keyframe_data_array_num" ).ToList();
		foreach ( var layer in PointerArray( action, "layer_array", "layer_array_num" ) )
		{
			foreach ( var strip in PointerArray( layer, "strip_array", "strip_array_num" ) )
			{
				var index = strip.Int( "data_index" );
				if ( (uint)index >= (uint)keyframeData.Count )
					continue;

				foreach ( var bag in PointerArray( keyframeData[index], "channelbag_array", "channelbag_array_num" ) )
					sets.Add( PointerArray( bag, "fcurve_array", "fcurve_array_num" ).ToList() );
			}
		}

		var legacy = action.List( "curves" ).ToList();
		if ( legacy.Count > 0 )
			sets.Add( legacy );

		return sets;
	}

	private Curve ReadCurve( BlendRef fcurve )
	{
		// pose.bones["name"].location
		var path = fcurve.PointedString( "rna_path" );
		const string prefix = "pose.bones[\"";
		if ( !path.StartsWith( prefix, StringComparison.Ordinal ) )
			return null;

		var end = path.LastIndexOf( "\"].", StringComparison.Ordinal );
		if ( end < prefix.Length )
			return null;

		var curve = new Curve
		{
			Bone = path[prefix.Length..end].Replace( "\\\"", "\"" ).Replace( "\\\\", "\\" ),
			Property = path[(end + 3)..],
			Index = fcurve.Int( "array_index" ),
		};

		var count = fcurve.Int( "totvert" );
		var keys = fcurve.Ref( "bezt" );
		var samples = fcurve.Target( "fpt" );
		if ( keys.IsValid && count > 0 )
		{
			count = Math.Min( count, keys.BlockCount );
			curve.Times = new float[count];
			curve.Values = new float[count];
			curve.LeftTimes = new float[count];
			curve.LeftValues = new float[count];
			curve.RightTimes = new float[count];
			curve.RightValues = new float[count];
			curve.Interpolation = new byte[count];
			for ( var index = 0; index < count; index++ )
			{
				var key = keys.At( index );
				var vectors = key.Floats( "vec" ); // handle, key, handle; each time, value, unused
				if ( vectors.Length < 9 )
					return null;

				curve.LeftTimes[index] = vectors[0];
				curve.LeftValues[index] = vectors[1];
				curve.Times[index] = vectors[3];
				curve.Values[index] = vectors[4];
				curve.RightTimes[index] = vectors[6];
				curve.RightValues[index] = vectors[7];
				curve.Interpolation[index] = (byte)key.Int( "ipo" );
			}
		}
		else if ( samples is not null && count > 0 )
		{
			// A baked curve: plain (time, value) samples
			var floats = MemoryMarshal.Cast<byte, float>( _file.Data.AsSpan( samples.Offset, samples.Length ) );
			count = Math.Min( count, floats.Length / 2 );
			curve.Times = new float[count];
			curve.Values = new float[count];
			for ( var index = 0; index < count; index++ )
			{
				curve.Times[index] = floats[index * 2];
				curve.Values[index] = floats[index * 2 + 1];
			}
		}

		return curve.Times.Length > 0 ? curve : null;
	}

	private void ReadActions()
	{
		if ( _scene.Bones.Count == 0 )
			return;

		var armatures = _scene.Bones.Select( x => x.Armature ).Distinct().ToList();
		var skipped = 0;
		foreach ( var action in _file.Datablocks( "AC" ) )
		{
			// The curves of whichever slot moves the most bones we have
			List<Curve> best = null;
			string bestArmature = null;
			var bestMatches = 0;
			foreach ( var set in ActionCurveSets( action ) )
			{
				var curves = set.Select( ReadCurve ).Where( x => x is not null ).ToList();
				if ( curves.Count == 0 )
					continue;

				var names = curves.Select( x => x.Bone ).ToHashSet( StringComparer.Ordinal );
				foreach ( var armature in armatures )
				{
					var matches = _scene.Bones.Count( x => x.Armature == armature && names.Contains( x.SourceName ) );
					if ( matches > bestMatches )
						(best, bestArmature, bestMatches) = (curves, armature, matches);
				}
			}

			if ( best is null )
			{
				skipped++;
				continue;
			}

			var first = best.Min( x => x.Times[0] );
			var last = best.Max( x => x.Times[^1] );

			// A manual frame range overrides the keys'
			if ( (action.Int( "flag" ) & (1 << 12)) != 0 && action.Float( "frame_end" ) > action.Float( "frame_start" ) )
			{
				first = action.Float( "frame_start" );
				last = action.Float( "frame_end" );
			}

			var start = (int)MathF.Round( first );
			var frameCount = Math.Clamp( (int)MathF.Round( last ) - start + 1, 1, 100000 );

			var byBone = best.GroupBy( x => x.Bone ).ToDictionary( x => x.Key, x => x.ToList(), StringComparer.Ordinal );
			var result = new BlendAction
			{
				Name = action.IdName,
				FrameRate = _scene.FrameRate,
				Bones = Enumerable.Range( 0, _scene.Bones.Count ).Where( x => _scene.Bones[x].Armature == bestArmature && byBone.ContainsKey( _scene.Bones[x].SourceName ) ).ToArray(),
				Frames = new Matrix4x4[frameCount][],
			};

			for ( var frame = 0; frame < frameCount; frame++ )
				result.Frames[frame] = Pose( bestArmature, byBone, start + frame );

			_scene.Actions.Add( result );
		}

		if ( skipped > 0 && _scene.Actions.Count == 0 && _file.Datablocks( "AC" ).Any() )
			_ = skipped; // actions that animate objects or materials, not bones: nothing to tell
	}

	/// <summary>Every bone's world matrix with an action's curves applied at a frame.</summary>
	private Matrix4x4[] Pose( string armature, Dictionary<string, List<Curve>> curves, float frame )
	{
		var bones = _scene.Bones;
		var world = new Matrix4x4[bones.Count];
		var pose = new Matrix4x4[bones.Count]; // armature space

		for ( var index = 0; index < bones.Count; index++ )
		{
			var bone = bones[index];
			if ( bone.Armature != armature )
			{
				world[index] = bone.World;
				continue;
			}

			var location = bone.PoseLocation;
			var scale = bone.PoseScale;
			var euler = bone.PoseEuler;
			var quaternion = new Vector4( bone.PoseQuaternion.W, bone.PoseQuaternion.X, bone.PoseQuaternion.Y, bone.PoseQuaternion.Z );
			var axisAngle = new Vector4( bone.PoseAngle, bone.PoseAxis.X, bone.PoseAxis.Y, bone.PoseAxis.Z );

			if ( curves.TryGetValue( bone.SourceName, out var list ) )
			{
				foreach ( var curve in list )
				{
					var value = curve.Evaluate( frame );
					switch ( curve.Property )
					{
						case "location": Set( ref location, curve.Index, value ); break;
						case "scale": Set( ref scale, curve.Index, value ); break;
						case "rotation_euler": Set( ref euler, curve.Index, value ); break;
						case "rotation_quaternion": Set4( ref quaternion, curve.Index, value ); break;
						case "rotation_axis_angle": Set4( ref axisAngle, curve.Index, value ); break;
					}
				}
			}

			var rotation = Rotation( bone.RotationMode, euler,
				Quat( [quaternion.X, quaternion.Y, quaternion.Z, quaternion.W] ),
				new Vector3( axisAngle.Y, axisAngle.Z, axisAngle.W ), axisAngle.X );

			var channel = Matrix4x4.CreateScale( scale ) * rotation;
			channel.Translation = location;

			if ( bone.Parent < 0 || bones[bone.Parent].Armature != armature )
			{
				pose[index] = channel * bone.Rest;
			}
			else
			{
				var parent = bones[bone.Parent];
				Matrix4x4.Invert( parent.Rest, out var parentRestInverse );
				var parentPose = pose[bone.Parent];

				// Inherit Scale: None
				if ( bone.InheritScaleMode is 4 or 5 )
					parentPose = WithoutScale( parentPose );

				pose[index] = channel * (bone.Rest * parentRestInverse) * parentPose;
			}

			world[index] = pose[index] * bone.ArmatureWorld;
		}

		return world;
	}

	private static Matrix4x4 WithoutScale( Matrix4x4 matrix )
	{
		static Vector3 Unit( Vector3 v ) => v.LengthSquared() > 1e-20f ? Vector3.Normalize( v ) : v;
		var x = Unit( new Vector3( matrix.M11, matrix.M12, matrix.M13 ) );
		var y = Unit( new Vector3( matrix.M21, matrix.M22, matrix.M23 ) );
		var z = Unit( new Vector3( matrix.M31, matrix.M32, matrix.M33 ) );
		return new Matrix4x4( x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, matrix.M41, matrix.M42, matrix.M43, 1 );
	}

	private static void Set( ref Vector3 vector, int index, float value )
	{
		if ( index == 0 ) vector.X = value;
		else if ( index == 1 ) vector.Y = value;
		else if ( index == 2 ) vector.Z = value;
	}

	private static void Set4( ref Vector4 vector, int index, float value )
	{
		if ( index == 0 ) vector.X = value;
		else if ( index == 1 ) vector.Y = value;
		else if ( index == 2 ) vector.Z = value;
		else if ( index == 3 ) vector.W = value;
	}
}
