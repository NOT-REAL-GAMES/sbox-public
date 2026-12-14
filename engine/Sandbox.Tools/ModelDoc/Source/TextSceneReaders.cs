using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;

namespace Sandbox.ModelDoc.Source;

using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

/// <summary>Wavefront OBJ. One mesh per object ("o"), or per group ("g") when the file has no objects.</summary>
internal static class ObjSceneReader
{
	public static SourceScene Read( byte[] data, string fileName )
	{
		var lines = Encoding.UTF8.GetString( data ).Split( '\n' );
		var hasObjects = lines.Any( x => x.StartsWith( "o ", StringComparison.Ordinal ) );

		var positions = new List<Vector3>();
		var hasNormals = false;
		var hasTexcoords = false;
		var meshes = new List<(string Name, List<uint> Indices)>();
		(string Name, List<uint> Indices) current = default;
		var polygon = new List<uint>( 8 );
		var materials = new List<string>();

		foreach ( var raw in lines )
		{
			var line = raw.Trim();
			if ( line.Length == 0 || line[0] == '#' )
				continue;

			var parts = line.Split( (char[])null, StringSplitOptions.RemoveEmptyEntries );
			switch ( parts[0] )
			{
				case "v" when parts.Length >= 4:
					positions.Add( new Vector3( Float( parts[1] ), Float( parts[2] ), Float( parts[3] ) ) );
					break;
				case "vn":
					hasNormals = true;
					break;
				case "usemtl" when parts.Length > 1:
					materials.Add( string.Join( " ", parts.Skip( 1 ) ) );
					break;
				case "vt":
					hasTexcoords = true;
					break;
				case "o" when hasObjects:
				case "g" when !hasObjects:
				{
					var name = parts.Length > 1 ? string.Join( " ", parts.Skip( 1 ) ) : fileName;
					current = meshes.FirstOrDefault( x => x.Name == name );
					if ( current.Indices is null )
					{
						current = (name, new List<uint>());
						meshes.Add( current );
					}

					break;
				}
				case "f":
				{
					if ( current.Indices is null )
					{
						current = (fileName, new List<uint>());
						meshes.Add( current );
					}

					polygon.Clear();
					for ( var index = 1; index < parts.Length; index++ )
					{
						var slash = parts[index].IndexOf( '/' );
						var text = slash >= 0 ? parts[index][..slash] : parts[index];
						if ( !int.TryParse( text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var vertex ) )
							continue;

						// Negative indices count back from the last vertex read
						vertex = vertex < 0 ? positions.Count + vertex : vertex - 1;
						if ( vertex >= 0 && vertex < positions.Count )
							polygon.Add( (uint)vertex );
					}

					SourceSceneReader.AddPolygon( current.Indices, polygon );
					break;
				}
			}
		}

		var converted = positions.Select( ToEngine ).ToArray();
		var scene = new SourceScene();
		foreach ( var material in materials )
			scene.AddMaterial( material );
		foreach ( var (name, indices) in meshes.Where( x => x.Indices.Count > 0 ) )
		{
			var mesh = new SourceSceneMesh { Name = name, Positions = converted, Indices = indices.ToArray() };
			mesh.Streams.Add( "position$0" );
			if ( hasNormals ) mesh.Streams.Add( "normal$0" );
			if ( hasTexcoords ) mesh.Streams.Add( "texcoord$0" );
			scene.Meshes.Add( mesh );
		}

		return scene;
	}

	// OBJ is Y up with -Z forward by convention; the engine is Z up, X forward
	private static Vector3 ToEngine( Vector3 v ) => new( v.Z, v.X, v.Y );

	private static float Float( string text ) =>
		float.TryParse( text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value ) ? value : 0;
}

/// <summary>Source 1 studiomdl data: a skeleton, its animation frames and one triangle mesh. Already Z up.</summary>
internal static class SmdSceneReader
{
	public static SourceScene Read( byte[] data, string fileName )
	{
		var lines = Encoding.UTF8.GetString( data ).Split( '\n' ).Select( x => x.Trim() ).ToArray();
		var scene = new SourceScene();
		var names = new Dictionary<int, (string Name, int Parent)>();
		var poses = new Dictionary<int, (Vector3 Position, Vector3 Rotation)>();
		var positions = new List<Vector3>();
		var indices = new List<uint>();
		var frames = 0;
		var morphFrames = 0;
		var section = "";
		var time = -1;
		var triangleLine = 0;

		foreach ( var line in lines )
		{
			if ( line.Length == 0 || line.StartsWith( "//", StringComparison.Ordinal ) )
				continue;

			if ( section == "" )
			{
				if ( line is "nodes" or "skeleton" or "triangles" or "vertexanimation" )
				{
					section = line;
					triangleLine = 0;
				}

				continue;
			}

			if ( line == "end" )
			{
				section = "";
				continue;
			}

			var parts = Tokens( line );
			switch ( section )
			{
				case "nodes" when parts.Count >= 3:
					names[Int( parts[0] )] = (parts[1], Int( parts[2] ));
					break;

				case "skeleton":
				case "vertexanimation":
					if ( parts[0] == "time" )
					{
						time = parts.Count > 1 ? Int( parts[1] ) : 0;
						if ( section == "skeleton" ) frames++;
						else morphFrames++;
						break;
					}

					if ( section == "skeleton" && time == 0 && parts.Count >= 7 )
					{
						poses[Int( parts[0] )] = (
							new Vector3( Float( parts[1] ), Float( parts[2] ), Float( parts[3] ) ),
							new Vector3( Float( parts[4] ), Float( parts[5] ), Float( parts[6] ) ));
					}

					break;

				case "triangles":
					// A material line, then three vertex lines
					if ( triangleLine++ % 4 == 0 )
					{
						scene.AddMaterial( Path.ChangeExtension( line, null ) );
						break;
					}

					if ( parts.Count < 4 )
						break;

					indices.Add( (uint)positions.Count );
					positions.Add( new Vector3( Float( parts[1] ), Float( parts[2] ), Float( parts[3] ) ) );
					break;
			}
		}

		foreach ( var (index, (name, parent)) in names.OrderBy( x => x.Key ) )
		{
			var pose = poses.TryGetValue( index, out var found ) ? found : default;
			var rotation = Quaternion.CreateFromRotationMatrix(
				Matrix4x4.CreateRotationX( pose.Rotation.X ) * Matrix4x4.CreateRotationY( pose.Rotation.Y ) * Matrix4x4.CreateRotationZ( pose.Rotation.Z ) );

			var parentName = parent >= 0 && names.TryGetValue( parent, out var parentNode ) ? parentNode.Name : "";
			scene.Bones.Add( new SourceSceneBone( name, parentName, pose.Position, Quaternion.Normalize( rotation ) ) );
		}

		if ( indices.Count > 0 )
		{
			var mesh = new SourceSceneMesh { Name = fileName, Positions = positions.ToArray(), Indices = indices.ToArray() };
			mesh.Streams.AddRange( ["position$0", "normal$0", "texcoord$0"] );
			if ( names.Count > 1 )
				mesh.Streams.AddRange( ["blendindices$0", "blendweights$0"] );

			scene.Meshes.Add( mesh );
		}

		// A file without triangles is an animation
		if ( indices.Count == 0 && frames > 0 )
			scene.Takes.Add( new SourceSceneTake( fileName, frames, 30 ) );

		if ( morphFrames > 1 )
		{
			for ( var frame = 1; frame < morphFrames; frame++ )
				scene.MorphChannels.Add( $"{fileName}_{frame}" );
		}

		return scene;
	}

	private static List<string> Tokens( string line )
	{
		var tokens = new List<string>();
		var index = 0;
		while ( index < line.Length )
		{
			if ( char.IsWhiteSpace( line[index] ) )
			{
				index++;
				continue;
			}

			if ( line[index] == '"' )
			{
				var end = line.IndexOf( '"', index + 1 );
				if ( end < 0 ) end = line.Length;
				tokens.Add( line.Substring( index + 1, end - index - 1 ) );
				index = end + 1;
				continue;
			}

			var start = index;
			while ( index < line.Length && !char.IsWhiteSpace( line[index] ) )
				index++;

			tokens.Add( line[start..index] );
		}

		return tokens;
	}

	private static int Int( string text ) =>
		int.TryParse( text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value ) ? value : -1;

	private static float Float( string text ) =>
		float.TryParse( text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value ) ? value : 0;
}
