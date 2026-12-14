using System.IO;

namespace Editor.MaterialEditor;

/// <summary>
/// The shaders a material can name: the ones with a source the material compiler can read, less the engine's own
/// passes, compute shaders and tools. A mounted game's compiled shaders have no source, so no material here can use them.
/// </summary>
internal static class MaterialShaderList
{
	static readonly string[] s_notMaterialFolders = ["/passes/", "/postprocess/", "/tools/", "/tests/", "/moviemaker/", "/ui/", "/legacy/"];

	static string[] s_paths = [];
	static string s_for;
	static RealTimeSince s_sinceRead = 1000;

	/// <summary>
	/// Shader paths as a material writes them (<c>shaders/standard.shader</c>), sorted: the ones the material at
	/// <paramref name="materialPath"/> can compile against. A shader in another content folder that isn't an active
	/// project's is one it can't.
	/// </summary>
	public static string[] For( string materialPath )
	{
		if ( s_sinceRead < 5 && s_for == materialPath ) return s_paths;
		s_sinceRead = 0;
		s_for = materialPath;

		var type = AssetType.Find( "shader" );
		if ( type is null ) return s_paths = [];

		return s_paths = [.. AssetSystem.All
			.Where( x => x.AssetType == type && !x.IsDeleted && IsMaterialShader( x ) )
			.Select( x => x.Path.Replace( '\\', '/' ) )
			.Distinct( StringComparer.OrdinalIgnoreCase )
			.Where( x => MaterialShaderDescription.CanFind( x, materialPath ) )
			.OrderBy( x => x, StringComparer.OrdinalIgnoreCase )];
	}

	/// <summary>A path as the picker lists it: without the folder every shader is in, or the extension.</summary>
	public static string Label( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return "";

		var label = path.Replace( '\\', '/' );
		if ( label.StartsWith( "shaders/", StringComparison.OrdinalIgnoreCase ) ) label = label["shaders/".Length..];
		if ( label.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) ) label = label[..^".shader".Length];
		return label;
	}

	static bool IsMaterialShader( Asset asset )
	{
		var path = "/" + asset.Path.Replace( '\\', '/' );
		if ( s_notMaterialFolders.Any( x => path.Contains( x, StringComparison.OrdinalIgnoreCase ) ) ) return false;

		var name = Path.GetFileNameWithoutExtension( path );
		if ( name.EndsWith( "_cs", StringComparison.OrdinalIgnoreCase ) || name.StartsWith( "cs_", StringComparison.OrdinalIgnoreCase ) || name.StartsWith( "tools_", StringComparison.OrdinalIgnoreCase ) ) return false;

		var source = asset.GetSourceFile( true );
		if ( string.IsNullOrEmpty( source ) || !File.Exists( source ) ) return false;

		try
		{
			// A shader the engine draws with itself says so in its header
			using var reader = new StreamReader( source );
			var head = new char[16384];
			var read = reader.ReadBlock( head, 0, head.Length );
			return !new string( head, 0, read ).Contains( "DevShader = true", StringComparison.OrdinalIgnoreCase );
		}
		catch ( IOException )
		{
			return false;
		}
	}
}
