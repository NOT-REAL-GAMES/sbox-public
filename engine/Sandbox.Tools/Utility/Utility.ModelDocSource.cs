using NativeEngine;

namespace Editor;

public static partial class EditorUtility
{
	public record struct SourceBone( string Name, string ParentName, Vector3 Position, Angles Angles );

	// The mounted content path ModelDoc source references record.
	public static string GetModelDocSourcePath( string absolutePath )
	{
		if ( string.IsNullOrWhiteSpace( absolutePath ) || !System.IO.Path.IsPathFullyQualified( absolutePath ) )
			return null;

		return AssetSystem.FindByPath( absolutePath )?.Path ??
			(FileSystem.Content?.GetRelativePath( absolutePath ) ?? FileSystem.Mounted?.GetRelativePath( absolutePath ))?.TrimStart( '/' );
	}

	// Asking the tool framework for a library that isn't there (Linux) takes the whole editor down with a fatal
	// "missing or corrupt files" dialog, so only ask when the interop found it at startup.
	internal static bool EnsureModelDocService() =>
		EngineTools.IsAvailable( "modeldoc_service" ) && g_pToolFramework2.InitEngineTool( "modeldoc_service" );

	/// <summary>Whether source files are read by the native ModelDoc service, or by the managed reader where it isn't built.</summary>
	internal static bool HasNativeModelDoc => EngineTools.IsAvailable( "modeldoc_service" );

	/// <summary>Finds a source file from a mounted path ("models/foo.fbx") or an absolute one.</summary>
	internal static string ResolveSourceFile( string filename )
	{
		if ( string.IsNullOrWhiteSpace( filename ) )
			return null;

		if ( System.IO.Path.IsPathFullyQualified( filename ) )
			return System.IO.File.Exists( filename ) ? filename : null;

		var relative = filename.Replace( '\\', '/' ).TrimStart( '/' );
		if ( AssetSystem.FindByPath( relative ) is { AbsolutePath: { Length: > 0 } absolute } && System.IO.File.Exists( absolute ) )
			return absolute;

		foreach ( var candidate in new[] { FileSystem.Content?.GetFullPath( relative ), FileSystem.Mounted?.GetFullPath( relative ) } )
		{
			if ( !string.IsNullOrWhiteSpace( candidate ) && System.IO.File.Exists( candidate ) )
				return candidate;
		}

		return null;
	}

	/// <summary>Reads a source file with the managed reader. Null (with a warning) when it can't be found or read.</summary>
	internal static Sandbox.ModelDoc.Source.SourceScene ReadSourceScene( string filename )
	{
		var path = ResolveSourceFile( filename );
		if ( path is null || !Sandbox.ModelDoc.Source.SourceSceneReader.CanRead( path ) )
			return null;

		try
		{
			return Sandbox.ModelDoc.Source.SourceSceneReader.Read( path );
		}
		catch ( System.Exception e )
		{
			Log.Warning( $"ModelDoc: couldn't read '{filename}': {e.Message}" );
			return null;
		}
	}

	internal static List<string> ReadStrings( CUtlVectorString list )
	{
		var strings = new List<string>( list.Count() );
		for ( var index = 0; index < list.Count(); index++ )
			strings.Add( list.Element( index ) );

		return strings;
	}

	/// <summary>
	/// The material slots a source mesh file uses, named the way material remaps name them ("metal.vmat").
	/// Read in managed code on every platform; the native service has no per-file query for them.
	/// </summary>
	public static IReadOnlyList<string> GetSourceMaterials( string filename ) =>
		string.IsNullOrWhiteSpace( filename ) ? [] : ReadSourceScene( filename )?.Materials.ToList() ?? [];

	public static IReadOnlyList<string> GetSourceMeshNames( string filename )
	{
		if ( string.IsNullOrWhiteSpace( filename ) )
			return [];

		if ( !HasNativeModelDoc )
			return ReadSourceScene( filename )?.Meshes.Select( x => x.Name ).Where( x => !string.IsNullOrWhiteSpace( x ) ).Distinct().ToList() ?? [];

		if ( !EnsureModelDocService() )
			return [];

		var list = CUtlVectorString.Create( 4, 4 );
		try
		{
			NativeEngine.ModelDoc.GetSourceMeshNames( filename, list );
			return ReadStrings( list ).Where( x => !string.IsNullOrWhiteSpace( x ) ).ToList();
		}
		finally
		{
			list.DeleteThis();
		}
	}

	public static IReadOnlyList<string> GetSourceMeshStreams( string filename )
	{
		if ( string.IsNullOrWhiteSpace( filename ) )
			return [];

		if ( !HasNativeModelDoc )
			return ReadSourceScene( filename )?.Streams.ToList() ?? [];

		if ( !EnsureModelDocService() )
			return [];

		var list = CUtlVectorString.Create( 8, 8 );
		try
		{
			NativeEngine.ModelDoc.GetSourceMeshStreams( filename, list );
			return ReadStrings( list ).Where( x => !string.IsNullOrWhiteSpace( x ) ).ToList();
		}
		finally
		{
			list.DeleteThis();
		}
	}

	public static IReadOnlyList<SourceBone> GetSourceSkeleton( string filename )
	{
		if ( string.IsNullOrWhiteSpace( filename ) )
			return [];

		if ( !HasNativeModelDoc )
		{
			return ReadSourceScene( filename )?.Bones.Select( x => new SourceBone( x.Name, x.Parent, x.Position,
				new Rotation( x.Rotation.X, x.Rotation.Y, x.Rotation.Z, x.Rotation.W ).Angles() ) ).ToList() ?? [];
		}

		if ( !EnsureModelDocService() )
			return [];

		CUtlVectorString boneNames = default;
		CUtlVectorString parentNames = default;
		CUtlVectorVector positions = default;
		CUtlVectorVector angles = default;
		try
		{
			boneNames = CUtlVectorString.Create( 4, 4 );
			parentNames = CUtlVectorString.Create( 4, 4 );
			positions = CUtlVectorVector.Create( 4, 4 );
			angles = CUtlVectorVector.Create( 4, 4 );
			NativeEngine.ModelDoc.GetSourceSkeleton( filename, boneNames, parentNames, positions, angles );

			var names = ReadStrings( boneNames );
			var parents = ReadStrings( parentNames );
			var bones = new List<SourceBone>( names.Count );
			for ( var index = 0; index < names.Count; index++ )
			{
				var angle = angles.Element( index );
				bones.Add( new SourceBone( names[index], parents[index], positions.Element( index ), new Angles( angle.x, angle.y, angle.z ) ) );
			}

			return bones;
		}
		finally
		{
			if ( !angles.IsNull ) angles.DeleteThis();
			if ( !positions.IsNull ) positions.DeleteThis();
			if ( !parentNames.IsNull ) parentNames.DeleteThis();
			if ( !boneNames.IsNull ) boneNames.DeleteThis();
		}
	}

	public record struct SourceMeshGeometry( Vector3[] Positions, uint[] Indices )
	{
		public int TriangleCount => Indices.Length / 3;
	}

	// An empty mesh name reads every mesh in the file.
	public static SourceMeshGeometry GetSourceMeshGeometry( string filename, string meshName = "" )
	{
		if ( string.IsNullOrWhiteSpace( filename ) )
			return new SourceMeshGeometry( [], [] );

		if ( !HasNativeModelDoc )
			return ManagedMeshGeometry( filename, meshName );

		if ( !EnsureModelDocService() )
			return new SourceMeshGeometry( [], [] );

		CUtlVectorVector positions = default;
		CUtlVectorUInt32 indices = default;
		try
		{
			positions = CUtlVectorVector.Create( 64, 64 );
			indices = CUtlVectorUInt32.Create( 64, 64 );
			NativeEngine.ModelDoc.GetSourceMeshGeometry( filename, meshName ?? "", positions, indices );

			var vertices = new Vector3[positions.Count()];
			for ( var index = 0; index < vertices.Length; index++ )
				vertices[index] = positions.Element( index );

			var triangles = new uint[indices.Count()];
			for ( var index = 0; index < triangles.Length; index++ )
				triangles[index] = indices.Element( index );

			return new SourceMeshGeometry( vertices, triangles );
		}
		finally
		{
			if ( !indices.IsNull ) indices.DeleteThis();
			if ( !positions.IsNull ) positions.DeleteThis();
		}
	}

	private static SourceMeshGeometry ManagedMeshGeometry( string filename, string meshName )
	{
		if ( ReadSourceScene( filename ) is not { } scene )
			return new SourceMeshGeometry( [], [] );

		var positions = new List<Vector3>();
		var indices = new List<uint>();
		foreach ( var mesh in scene.Meshes )
		{
			if ( !string.IsNullOrEmpty( meshName ) && !string.Equals( mesh.Name, meshName, System.StringComparison.Ordinal ) )
				continue;

			var baseIndex = (uint)positions.Count;
			foreach ( var position in mesh.Positions )
				positions.Add( position );

			foreach ( var index in mesh.Indices )
				indices.Add( baseIndex + index );
		}

		return new SourceMeshGeometry( positions.ToArray(), indices.ToArray() );
	}
}
