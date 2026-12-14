using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace Sandbox.ModelDoc.Source;

using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

/// <summary>
/// What ModelDoc needs to know about a source mesh file (FBX, OBJ, SMD, DMX, Blender) to edit a model: its mesh names,
/// vertex streams, skeleton, triangles, morph channels and animation takes. Read in managed code so the editor
/// works where the native ModelDoc service isn't built (Linux).
/// </summary>
public sealed class SourceScene
{
	public List<SourceSceneMesh> Meshes { get; } = new();

	/// <summary>Parents come before their children.</summary>
	public List<SourceSceneBone> Bones { get; } = new();

	public List<string> MorphChannels { get; } = new();

	/// <summary>Material slot names as a model's material remaps name them ("metal.vmat").</summary>
	public List<string> Materials { get; } = new();

	internal void AddMaterial( string name )
	{
		if ( string.IsNullOrWhiteSpace( name ) )
			return;

		name = name.Replace( '\\', '/' );
		if ( !name.EndsWith( ".vmat", StringComparison.OrdinalIgnoreCase ) )
			name += ".vmat";

		if ( !Materials.Contains( name, StringComparer.OrdinalIgnoreCase ) )
			Materials.Add( name );
	}

	public List<SourceSceneTake> Takes { get; } = new();

	/// <summary>Every stream any mesh holds, in first-seen order.</summary>
	public IEnumerable<string> Streams
	{
		get
		{
			var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			foreach ( var mesh in Meshes )
			{
				foreach ( var stream in mesh.Streams )
				{
					if ( seen.Add( stream ) )
						yield return stream;
				}
			}
		}
	}
}

public sealed class SourceSceneMesh
{
	public string Name { get; init; }
	public List<string> Streams { get; } = new();

	/// <summary>Positions in model space: the file's axes and units converted the way the model compiler converts them.</summary>
	public Vector3[] Positions { get; set; } = [];

	/// <summary>Triangle list into <see cref="Positions"/>.</summary>
	public uint[] Indices { get; set; } = [];
}

/// <summary>A bone's transform relative to its parent, in model space.</summary>
public readonly record struct SourceSceneBone( string Name, string Parent, Vector3 Position, Quaternion Rotation );

public readonly record struct SourceSceneTake( string Name, int FrameCount, float FrameRate );

public static class SourceSceneReader
{
	private static readonly Dictionary<string, (DateTime Time, long Length, SourceScene Scene)> s_cache = new( StringComparer.Ordinal );

	public static bool CanRead( string path )
	{
		var extension = Path.GetExtension( path ).ToLowerInvariant();
		return extension is ".fbx" or ".obj" or ".smd" or ".vta" or ".dmx" or ".blend";
	}

	/// <summary>
	/// Reads a source file from an absolute path. The result is cached until the file changes. Throws
	/// <see cref="InvalidDataException"/> when the file can't be understood.
	/// </summary>
	public static SourceScene Read( string absolutePath )
	{
		var info = new FileInfo( absolutePath );
		if ( !info.Exists )
			throw new FileNotFoundException( $"Source file '{absolutePath}' does not exist.", absolutePath );

		lock ( s_cache )
		{
			if ( s_cache.TryGetValue( absolutePath, out var cached ) && cached.Time == info.LastWriteTimeUtc && cached.Length == info.Length )
				return cached.Scene;
		}

		var data = File.ReadAllBytes( absolutePath );
		var scene = Path.GetExtension( absolutePath ).ToLowerInvariant() switch
		{
			".fbx" => FbxSceneReader.Read( data ),
			".obj" => ObjSceneReader.Read( data, Path.GetFileNameWithoutExtension( absolutePath ) ),
			".smd" or ".vta" => SmdSceneReader.Read( data, Path.GetFileNameWithoutExtension( absolutePath ) ),
			".dmx" => DmxSceneReader.Read( data ),
			".blend" => Blend.BlendExport.ToSourceScene( Blend.BlendSceneReader.Read( data, absolutePath ), x => x.Name ),
			_ => throw new InvalidDataException( $"'{Path.GetExtension( absolutePath )}' files can't be read." )
		};

		lock ( s_cache )
			s_cache[absolutePath] = (info.LastWriteTimeUtc, info.Length, scene);

		return scene;
	}

	/// <summary>Appends a polygon as a triangle fan.</summary>
	internal static void AddPolygon( List<uint> indices, List<uint> polygon )
	{
		for ( var index = 1; index + 1 < polygon.Count; index++ )
		{
			indices.Add( polygon[0] );
			indices.Add( polygon[index] );
			indices.Add( polygon[index + 1] );
		}
	}
}
