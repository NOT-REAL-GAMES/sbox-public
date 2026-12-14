using NativeEngine;
using System;

namespace Editor;

/// <summary>
/// A material editor's live preview: compiles a material from text that isn't saved yet and has everything using the
/// material draw with the result. The text is compiled to the material's compiled file as a save would compile it, its
/// made textures beside it, and the loaded material is reloaded; the source file isn't touched.
/// <para>
/// An in-memory replacement (<see cref="Asset.SetInMemoryReplacement"/>) isn't used for this: a made texture of such a
/// compile isn't written anywhere it can be loaded from, so a material whose edit changes how a texture is packed would
/// lose that texture, and nothing would draw with it.
/// </para>
/// </summary>
public static class MaterialPreviewCompile
{
	/// <summary>Compile <paramref name="text"/> as the material and reload it. False when it doesn't compile.</summary>
	public static bool Compile( Asset asset, string text )
	{
		if ( asset?.AbsolutePath is not { Length: > 0 } path || string.IsNullOrWhiteSpace( text ) )
			return false;

		if ( !IResourceCompilerSystem.GenerateResourceFile( path, text ) )
			return false;

		g_pResourceSystem.ReloadResource( asset.Path );
		return true;
	}

	/// <summary>Compile the material from its source file again, undoing <see cref="Compile"/>. False when it doesn't compile.</summary>
	public static bool Restore( Asset asset )
	{
		if ( asset is null )
			return false;

		var compiled = asset.Compile( true );
		g_pResourceSystem.ReloadResource( asset.Path );
		return compiled;
	}
}
