using System;
using System.IO;
using System.Text;
using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;
using Sandbox.ModelDoc.Source.Blend;

namespace Editor;

/// <summary>
/// Imports Blender files. The model compiler doesn't read them, so a file "hero.blend" is converted into a folder
/// "hero_blend" beside it: its meshes, skeleton, skin and shape keys as hero.dmx, each action as an animation DMX,
/// and a material (.vmat) for each Blender material with its textures. Saving the Blender file again converts it
/// again, which recompiles the models made from it. Materials are written once and are yours to edit from then on.
/// </summary>
public static class BlendImporter
{
	/// <summary>
	/// What an import made. Folder is the absolute path it wrote to; Model is the model DMX as ModelDoc references it
	/// ("models/hero_blend/hero.dmx"); Animations holds each action's name and its animation DMX; Materials are
	/// resource paths; Warnings say what the file holds that couldn't be carried over.
	/// </summary>
	public sealed record Result( string Folder, string Model, IReadOnlyList<(string Name, string Path)> Animations, IReadOnlyList<string> Materials, IReadOnlyList<string> Warnings, int MeshCount, int BoneCount, int MorphCount );

	public static bool IsBlendFile( string path ) =>
		string.Equals( Path.GetExtension( path ), ".blend", StringComparison.OrdinalIgnoreCase );

	/// <summary>Where a Blender file's converted files go: a folder beside it.</summary>
	public static string OutputFolder( string blendPath ) =>
		Path.Combine( Path.GetDirectoryName( Path.GetFullPath( blendPath ) ) ?? "", FileName( Path.GetFileNameWithoutExtension( blendPath ) ) + "_blend" );

	/// <summary>Resource paths are lower case and plain.</summary>
	private static string FileName( string name )
	{
		var builder = new StringBuilder( name.Length );
		foreach ( var c in name.Trim().ToLowerInvariant() )
			builder.Append( char.IsAsciiLetterOrDigit( c ) || c == '_' || c == '-' ? c : '_' );

		return builder.Length == 0 ? "unnamed" : builder.ToString();
	}

	private static string ContentPath( string absolutePath )
	{
		// The folder may be new, so ask about the nearest one that exists
		var directory = Path.GetDirectoryName( absolutePath );
		var tail = Path.GetFileName( absolutePath );
		while ( !string.IsNullOrEmpty( directory ) && !Directory.Exists( directory ) )
		{
			tail = Path.GetFileName( directory ) + "/" + tail;
			directory = Path.GetDirectoryName( directory );
		}

		var relative = (FileSystem.Content?.GetRelativePath( directory ) ?? FileSystem.Mounted?.GetRelativePath( directory ))?.Replace( '\\', '/' ).Trim( '/' );
		if ( relative is null )
			return null;

		return (relative.Length == 0 ? tail : relative + "/" + tail).ToLowerInvariant();
	}

	/// <summary>
	/// Converts a Blender file inside a mounted Assets folder. Throws <see cref="InvalidDataException"/> when the file
	/// can't be read, <see cref="InvalidOperationException"/> when it isn't under a mounted Assets folder.
	/// </summary>
	public static Result Import( string blendPath )
	{
		blendPath = Path.GetFullPath( blendPath );
		var scene = BlendSceneReader.Read( File.ReadAllBytes( blendPath ), blendPath );
		if ( scene.Meshes.Count == 0 && scene.Bones.Count == 0 )
			throw new InvalidDataException( "The Blender file has no meshes or armatures in its scene." );

		var folder = OutputFolder( blendPath );
		var folderPath = ContentPath( Path.Combine( folder, "x" ) )?[..^2]
			?? throw new InvalidOperationException( "The Blender file isn't inside a mounted Assets folder." );

		Directory.CreateDirectory( folder );
		var warnings = new List<string>( scene.Warnings.Distinct() );
		var name = FileName( Path.GetFileNameWithoutExtension( blendPath ) );

		// Materials, named apart when two only differ by what a file name can't hold
		var materialPaths = new Dictionary<BlendMaterial, string>();
		var usedNames = new HashSet<string>( StringComparer.Ordinal );
		foreach ( var material in scene.Materials )
		{
			var fileName = FileName( material.Name );
			for ( var suffix = 2; !usedNames.Add( fileName ); suffix++ )
				fileName = $"{FileName( material.Name )}_{suffix}";

			materialPaths[material] = $"{folderPath}/{fileName}";
			var file = Path.Combine( folder, fileName + ".vmat" );
			if ( !File.Exists( file ) )
				File.WriteAllText( file, BlendMaterialWriter.Write( material, folder, folderPath, warnings ) );
		}

		WriteIfChanged( Path.Combine( folder, name + ".dmx" ), BlendExport.Model( scene, name, x => materialPaths[x] ) );

		var animations = new List<(string, string)>();
		foreach ( var action in scene.Actions )
		{
			var fileName = $"{name}_{FileName( action.Name )}";
			for ( var suffix = 2; !usedNames.Add( "@" + fileName ); suffix++ )
				fileName = $"{name}_{FileName( action.Name )}_{suffix}";

			WriteIfChanged( Path.Combine( folder, fileName + ".dmx" ), BlendExport.Animation( scene, action ) );
			animations.Add( (action.Name, $"{folderPath}/{fileName}.dmx") );
		}

		return new Result( folder, $"{folderPath}/{name}.dmx", animations, materialPaths.Values.Select( x => x + ".vmat" ).ToList(), warnings.Distinct().ToList(),
			scene.Meshes.Count, scene.Bones.Count, scene.Meshes.SelectMany( x => x.ShapeKeys ).Select( x => x.Name ).Distinct().Count() );
	}

	/// <summary>An unchanged file keeps its date, so nothing made from it is rebuilt.</summary>
	internal static void WriteIfChanged( string path, byte[] data )
	{
		if ( File.Exists( path ) && new FileInfo( path ).Length == data.Length && File.ReadAllBytes( path ).AsSpan().SequenceEqual( data ) )
			return;

		File.WriteAllBytes( path, data );
	}

	/// <summary>A new model document for an import: its meshes (LOD, collision and hull meshes sorted by their names) and an animation per action.</summary>
	public static ModelDocDocument CreateDocument( Result import )
	{
		var document = ModelDocDocument.CreateEmpty();
		ModelDocEditorOperations.InitFromMesh( document, import.Model, EditorUtility.GetSourceMeshNames( import.Model ) );

		// The DMX names each material by its path, so nothing needs overriding
		foreach ( var group in document.RootNode.SelfAndDescendants().Where( x => x.ClassName == "DefaultMaterialGroup" ).ToList() )
			group.Remove();

		if ( import.Animations.Count > 0 )
		{
			// Sequences on the model itself. The schema only knows animation graph clips, which the Model Editor's
			// "Convert Animations to Clips" makes from these.
			var files = new Kv3ArrayValue();
			foreach ( var (name, path) in import.Animations )
			{
				var file = new Kv3ObjectValue();
				file.Members.Add( new Kv3Member( "_class", new Kv3StringValue( "AnimFile" ) ) );
				file.Members.Add( new Kv3Member( "name", new Kv3StringValue( name ) ) );
				file.Members.Add( new Kv3Member( "source_filename", new Kv3StringValue( path ) ) );
				files.Values.Add( file );
			}

			var list = new Kv3ObjectValue();
			list.Members.Add( new Kv3Member( "_class", new Kv3StringValue( "AnimationList" ) ) );
			list.Members.Add( new Kv3Member( "children", files ) );
			list.Members.Add( new Kv3Member( "default_root_bone_name", new Kv3StringValue( "" ) ) );
			document.RootNode.GetChildrenValue().Values.Add( list );
		}

		return document;
	}

	/// <summary>Converts a Blender file and writes a model (.vmdl) for it. Returns the import; the model is registered as an asset.</summary>
	public static Result CreateModel( string blendPath, string modelPath )
	{
		var import = Import( blendPath );
		var directory = Path.GetDirectoryName( Path.GetFullPath( modelPath ) );
		if ( !string.IsNullOrEmpty( directory ) )
			Directory.CreateDirectory( directory );

		CreateDocument( import ).Save( modelPath );
		AssetSystem.RegisterFile( modelPath );
		Report( blendPath, import );
		return import;
	}

	private static void Report( string blendPath, Result import )
	{
		Log.Info( $"Imported '{Path.GetFileName( blendPath )}': {import.MeshCount} meshes, {import.BoneCount} bones, {import.MorphCount} shape keys, {import.Animations.Count} animations, {import.Materials.Count} materials." );
		foreach ( var warning in import.Warnings )
			Log.Warning( $"{Path.GetFileName( blendPath )}: {warning}" );
	}

	/// <summary>A Blender file that has been imported is converted again whenever it's saved.</summary>
	[Event( "content.changed" )]
	private static void OnContentChanged( string filename )
	{
		if ( !IsBlendFile( filename ) )
			return;

		try
		{
			var path = Path.IsPathFullyQualified( filename ) && File.Exists( filename ) ? filename : FileSystem.Content?.GetFullPath( filename );
			if ( string.IsNullOrEmpty( path ) || !File.Exists( path ) || !Directory.Exists( OutputFolder( path ) ) )
				return;

			Report( path, Import( path ) );
		}
		catch ( Exception e )
		{
			Log.Warning( $"Couldn't import '{filename}' again: {e.Message}" );
		}
	}
}

/// <summary>
/// Writes a material for the engine's Proxima shader from what a Blender material's Principled BSDF holds. Proxima draws
/// transparency as a dither, so Blender's clipped, hashed and blended materials all use its alpha test.
/// </summary>
internal static class BlendMaterialWriter
{
	private const string Shader = "shaders/proxima.shader";

	public static string Write( BlendMaterial material, string folder, string folderPath, List<string> warnings )
	{
		string Texture( BlendTexture texture, string role ) =>
			texture is null ? null : BlendTextureImporter.Import( texture, folder, folderPath, warnings, material.Name, role );

		static string Number( float value ) => value.ToString( "0.000", System.Globalization.CultureInfo.InvariantCulture );
		static float Gamma( float linear ) => linear <= 0.0031308f ? MathF.Max( 0, linear ) * 12.92f : 1.055f * MathF.Pow( MathF.Min( linear, 1 ), 1 / 2.4f ) - 0.055f;
		static string Colour( float r, float g, float b ) => $"[{Number( r )} {Number( g )} {Number( b )} 0.000]";

		var color = Texture( material.ColorTexture, "colour" );
		var normal = Texture( material.NormalTexture, "normal" );
		BlendTexture[] maskTextures = [material.MetallicTexture, material.RoughnessTexture, material.SpecularTexture];
		var masks = BlendTextureImporter.ImportMasks( maskTextures, folder, folderPath, warnings, material.Name );
		var emission = Texture( material.EmissionTexture, "emission" );
		var alpha = Texture( material.AlphaTexture, "alpha" );
		var glows = material.EmissionStrength > 0 && (emission is not null || material.Emission != System.Numerics.Vector3.Zero);

		// An image scales a whole value; one that couldn't be read leaves what Blender starts a material with
		float Mask( int index, float value, float fallback ) => maskTextures[index] is null || masks.Holds[index] ? value : fallback;

		var text = new StringBuilder();
		text.AppendLine( "// Made from a Blender material. It isn't written again, so edit it freely; delete it to have the next import remake it." );
		text.AppendLine();
		text.AppendLine( "Layer0" );
		text.AppendLine( "{" );
		text.AppendLine( $"\tshader \"{Shader}\"" );
		text.AppendLine();

		if ( material.AlphaMode != BlendAlphaMode.Opaque )
		{
			text.AppendLine( "\tF_USE_ALPHA_TEST 1" );
			text.AppendLine();
		}

		text.AppendLine( $"\tTextureColor \"{color ?? "materials/default/default_color.tga"}\"" );
		text.AppendLine( $"\tg_vColorTint \"{Colour( Gamma( material.BaseColor.X ), Gamma( material.BaseColor.Y ), Gamma( material.BaseColor.Z ) )}\"" );
		text.AppendLine( $"\tTextureNormal \"{normal ?? "materials/default/default_normal.tga"}\"" );
		if ( normal is not null )
			text.AppendLine( $"\tg_flNormalScale \"{Number( material.NormalStrength )}\"" );

		if ( masks.Path is not null )
			text.AppendLine( $"\tTextureOrs \"{masks.Path}\"" );

		text.AppendLine( $"\tg_flMetalness \"{Number( Mask( 0, material.Metallic, 0 ) )}\"" );
		text.AppendLine( $"\tg_flRoughness \"{Number( Mask( 1, material.Roughness, 0.5f ) )}\"" );
		text.AppendLine( $"\tg_flSpecular \"{Number( Mask( 2, material.Specular, 0.5f ) )}\"" );

		// Light passes through only as much as the material scatters beneath its surface in Blender
		text.AppendLine( $"\tg_flSssScale \"{Number( 0.5f * material.Subsurface )}\"" );
		text.AppendLine( $"\tg_flSssAmbient \"{Number( 0.5f * material.Subsurface )}\"" );

		if ( glows )
		{
			text.AppendLine( $"\tTextureEmission \"{emission ?? Colour( Gamma( material.Emission.X ), Gamma( material.Emission.Y ), Gamma( material.Emission.Z ) )}\"" );
			text.AppendLine( $"\tg_flEmissionStrength \"{Number( material.EmissionStrength )}\"" );
		}

		if ( material.AlphaMode != BlendAlphaMode.Opaque )
			text.AppendLine( $"\tTextureTranslucency \"{alpha ?? Colour( material.Alpha, material.Alpha, material.Alpha )}\"" );

		text.AppendLine( "}" );
		return text.ToString();
	}
}

/// <summary>Brings a Blender material's image into the project: copied, or made into an image the material can read.</summary>
internal static class BlendTextureImporter
{
	/// <summary>An image's file, and the name and extension it goes by in the project; null, with a warning, when there's no using it.</summary>
	private static (byte[] Bytes, string Name, string Extension)? Load( BlendTexture texture, List<string> warnings, string materialName, string role )
	{
		byte[] bytes = texture.Packed;
		var sourceName = texture.Path is null ? texture.Name : Path.GetFileName( texture.Path );
		if ( bytes is null )
		{
			if ( !File.Exists( texture.Path ) )
			{
				warnings.Add( $"Material '{materialName}': the {role} image '{texture.Path}' doesn't exist, so the material has none." );
				return null;
			}

			bytes = File.ReadAllBytes( texture.Path );
		}

		var extension = Path.GetExtension( sourceName ).ToLowerInvariant();
		if ( extension.Length is < 2 or > 5 || texture.Packed is not null )
			extension = Sniff( bytes ) ?? (extension.Length is < 2 or > 5 ? ".png" : extension);

		if ( extension is ".tif" or ".tiff" )
		{
			warnings.Add( $"Material '{materialName}': its {role} image '{sourceName}' is a TIFF, which the engine can't read. Save it as PNG in Blender and import again." );
			return null;
		}

		return (bytes, Sanitize( Path.GetFileNameWithoutExtension( sourceName ) ), extension);
	}

	/// <summary>What sets a texture's channel and inversion apart in a file name.</summary>
	private static string Suffix( BlendTexture texture ) =>
		(texture.Channel >= 0 ? "_" + "rgba"[texture.Channel] : "") + (texture.Invert ? "_inverted" : "");

	/// <summary>Whether a file made from images is still newer than all of them.</summary>
	private static bool IsCurrent( string target, params BlendTexture[] sources ) =>
		File.Exists( target ) && sources.All( x => x?.Path is null || File.GetLastWriteTimeUtc( target ) >= File.GetLastWriteTimeUtc( x.Path ) );

	private static readonly string[] MaskRoles = ["metalness", "roughness", "specular"];

	/// <summary>
	/// Packs a material's metalness, roughness and specular images into the red, green and blue of the one image Proxima
	/// reads them from. Says which of them it holds; one it doesn't is white there, so the material's own number is used
	/// as it is. Path is null when it holds none.
	/// </summary>
	public static (string Path, bool[] Holds) ImportMasks( BlendTexture[] textures, string folder, string folderPath, List<string> warnings, string materialName )
	{
		var files = textures.Select( ( x, i ) => x is null ? null : Load( x, warnings, materialName, MaskRoles[i] ) ).ToArray();
		var holds = files.Select( x => x is not null ).ToArray();
		if ( !holds.Contains( true ) )
			return (null, holds);

		if ( IsCurrent( Path.Combine( folder, FileName() ), textures ) )
			return ($"{folderPath}/{FileName()}", holds);

		var images = new Bitmap[files.Length];
		try
		{
			for ( var i = 0; i < files.Length; i++ )
			{
				if ( files[i] is not { } file )
					continue;

				images[i] = Decode( file.Bytes );
				holds[i] = images[i] is not null;
				if ( !holds[i] )
					warnings.Add( $"Material '{materialName}': its {MaskRoles[i]} image '{file.Name}{file.Extension}' couldn't be opened, so the material has none." );
			}

			if ( !holds.Contains( true ) )
				return (null, holds);

			// The largest image's size, each stretched to it
			var width = images.Max( x => x?.Width ?? 0 );
			var height = images.Max( x => x?.Height ?? 0 );
			var values = images.Select( ( x, i ) => x is null ? null : Values( x, textures[i], width, height ) ).ToArray();

			var pixels = new Color[width * height];
			for ( var i = 0; i < pixels.Length; i++ )
				pixels[i] = new Color( values[0]?[i] ?? 1, values[1]?[i] ?? 1, values[2]?[i] ?? 1, 1 );

			using var packed = new Bitmap( width, height );
			packed.SetPixels( pixels );
			File.WriteAllBytes( Path.Combine( folder, FileName() ), packed.ToPng() );
			return ($"{folderPath}/{FileName()}", holds);
		}
		finally
		{
			foreach ( var image in images )
				image?.Dispose();
		}

		// Named by what it holds, so materials that share images share this
		string FileName() =>
			string.Concat( files.Select( ( x, i ) => holds[i] ? $"{x.Value.Name}{Suffix( textures[i] )}_{MaskRoles[i]}_" : "" ) ) + "ors.png";
	}

	/// <summary>A texture's value at each pixel of its image, stretched to a size.</summary>
	private static float[] Values( Bitmap bitmap, BlendTexture texture, int width, int height )
	{
		using var resized = bitmap.Width == width && bitmap.Height == height ? null : bitmap.Resize( width, height );
		return Array.ConvertAll( (resized ?? bitmap).GetPixels32(), pixel =>
		{
			var value = (texture.Channel switch { 1 => pixel.g, 2 => pixel.b, 3 => pixel.a, _ => pixel.r }) / 255f;
			return texture.Invert ? 1 - value : value;
		} );
	}

	public static string Import( BlendTexture texture, string folder, string folderPath, List<string> warnings, string materialName, string role )
	{
		if ( Load( texture, warnings, materialName, role ) is not var (bytes, baseName, extension) )
			return null;

		// One channel, or inverted: a new image
		if ( texture.Channel >= 0 || texture.Invert )
		{
			var suffix = Suffix( texture );
			var target = Path.Combine( folder, baseName + suffix + ".png" );
			if ( IsCurrent( target, texture ) )
				return $"{folderPath}/{baseName}{suffix}.png";

			using var bitmap = Decode( bytes );
			if ( bitmap is not null )
			{
				var pixels = bitmap.GetPixels();
				for ( var index = 0; index < pixels.Length; index++ )
				{
					var pixel = pixels[index];
					if ( texture.Channel >= 0 )
					{
						var value = texture.Channel switch { 0 => pixel.r, 1 => pixel.g, 2 => pixel.b, _ => pixel.a };
						pixel = new Color( value, value, value, 1 );
					}

					if ( texture.Invert )
						pixel = new Color( 1 - pixel.r, 1 - pixel.g, 1 - pixel.b, pixel.a );

					pixels[index] = pixel;
				}

				bitmap.SetPixels( pixels );
				File.WriteAllBytes( target, bitmap.ToPng() );
				return $"{folderPath}/{baseName}{suffix}.png";
			}

			warnings.Add( $"Material '{materialName}': its {role} is {(texture.Channel >= 0 ? "one channel of" : "the inverse of")} '{baseName}{extension}', which couldn't be opened to take that from; the whole image is used." );
		}

		// Already in the project: use it where it is
		if ( texture.Packed is null && InContent( texture.Path ) is { } existing )
			return existing;

		var copy = Path.Combine( folder, baseName + extension );
		if ( !File.Exists( copy ) || new FileInfo( copy ).Length != bytes.Length )
			File.WriteAllBytes( copy, bytes );

		return $"{folderPath}/{baseName}{extension}";
	}

	private static Bitmap Decode( byte[] bytes )
	{
		try
		{
			return Bitmap.CreateFromBytes( bytes );
		}
		catch ( Exception )
		{
			return null;
		}
	}

	private static string InContent( string path )
	{
		var relative = (FileSystem.Content?.GetRelativePath( path ) ?? FileSystem.Mounted?.GetRelativePath( path ))?.Replace( '\\', '/' ).Trim( '/' );
		return string.IsNullOrEmpty( relative ) ? null : relative;
	}

	private static string Sanitize( string name )
	{
		var builder = new StringBuilder( name.Length );
		foreach ( var c in name.Trim().ToLowerInvariant() )
			builder.Append( char.IsAsciiLetterOrDigit( c ) || c == '_' || c == '-' ? c : '_' );

		return builder.Length == 0 ? "image" : builder.ToString();
	}

	private static string Sniff( byte[] data )
	{
		if ( data.Length < 12 ) return null;
		if ( data[0] == 0x89 && data[1] == 'P' && data[2] == 'N' && data[3] == 'G' ) return ".png";
		if ( data[0] == 0xFF && data[1] == 0xD8 ) return ".jpg";
		if ( data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[8] == 'W' && data[9] == 'E' ) return ".webp";
		if ( (data[0] == 'I' && data[1] == 'I' && data[2] == 42) || (data[0] == 'M' && data[1] == 'M' && data[3] == 42) ) return ".tif";
		if ( data[0] == 'B' && data[1] == 'M' ) return ".bmp";
		if ( data[0] == 0x76 && data[1] == 0x2F && data[2] == 0x31 && data[3] == 0x01 ) return ".exr";
		if ( data[0] == '8' && data[1] == 'B' && data[2] == 'P' && data[3] == 'S' ) return ".psd";
		return null;
	}
}
