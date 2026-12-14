using Sandbox.Resources;
using Sandbox.UI.Construct;
using System.IO;

namespace Editor.MaterialEditor;

/// <summary>
/// An input texture of a material: its image, or the colour it's given in place of one. Click opens the texture picker
/// (<see cref="TexturePickerWindow"/>), which previews on the material while it's open; an image file can be dropped on
/// it, and right-click has the usual actions.
/// </summary>
[CustomEditor( typeof( string ), NamedEditor = "material.texture" )]
internal sealed class MaterialTextureControl : BaseControl
{
	string _shown;
	bool _shownSet;
	Sandbox.UI.Menu _menu;

	public MaterialTextureControl()
	{
		AddClass( "material-texture" );
	}

	MaterialProperty Slot => Property as MaterialProperty;

	public override void Rebuild()
	{
		if ( Property is null ) return;

		Tooltip = $"Pick {Property.DisplayName}";
		_shown = null;
		_shownSet = false;
		DeleteChildren( true );
		Refresh();
	}

	public override void Tick()
	{
		base.Tick();
		Refresh();
	}

	void Refresh()
	{
		if ( Slot is not { } slot ) return;

		var value = slot.Raw;
		var isSet = value is not null;
		value ??= slot.Variable?.DefaultTexture;

		if ( _shown == value && _shownSet == isSet && ChildrenCount > 0 ) return;
		_shown = value;
		_shownSet = isSet;

		DeleteChildren( true );
		SetClass( "unset", !isSet );
		SetClass( "missing", false );

		if ( string.IsNullOrWhiteSpace( value ) )
		{
			Add.Icon( "image", "icon" );
			Add.Label( "Texture", "placeholder" );
			return;
		}

		if ( MaterialDocument.IsVector( value ) )
		{
			var vector = MaterialDocument.ParseVector( value );
			var color = new Color( vector.x, vector.y, vector.z, 1 );
			Add.Panel( "thumb swatch" ).Style.BackgroundColor = color;
			Add.Label( "Color", "name" );
			Add.Label( color.Hex, "path" );
			return;
		}

		var asset = AssetSystem.FindByPath( value );
		if ( asset is not null && !asset.IsDeleted )
		{
			Add.Panel( "thumb" ).Style.BackgroundImage = Texture.Load( $"thumb:{asset.RelativePath}" );
			Add.Label( asset.Name, "name" );
			Add.Label( asset.RelativePath, "path" );
		}
		else if ( isSet )
		{
			SetClass( "missing", true );
			Add.Icon( "error", "icon" );
			Add.Label( "Missing Texture", "name" );
			Add.Label( value, "path" );
		}
		else
		{
			// The shader's own default, which needn't be a file here
			Add.Icon( "image", "icon" );
			Add.Label( Path.GetFileNameWithoutExtension( value ), "placeholder" );
		}
	}

	protected override void OnClick( MousePanelEvent e )
	{
		base.OnClick( e );
		OpenPicker();
	}

	void OpenPicker()
	{
		if ( Slot is not { IsEditable: true } slot ) return;

		var folder = Path.GetDirectoryName( AssetSystem.FindByPath( slot.MaterialPath )?.RelativePath );
		TexturePickerWindow.Open( this, new MaterialTextureValue( slot ), MaterialTextureValue.CanHold, folder );
	}

	protected override void OnRightClick( MousePanelEvent e )
	{
		e.StopPropagation();
		_menu?.Delete( true );

		if ( Slot is not { } slot ) return;

		var value = slot.Raw;
		var asset = value is not null && !MaterialDocument.IsVector( value ) ? AssetSystem.FindByPath( value ) : null;
		var menu = new Sandbox.UI.Menu();
		_menu = menu;

		menu.AddOption( "Pick Texture...", "texture", OpenPicker ).Enabled = slot.IsEditable;
		menu.AddOption( "Find in Asset Browser", "search", () => LocalAssetBrowser.OpenTo( asset, true ) ).Enabled = asset is not null;
		menu.AddSeparator();
		menu.AddOption( "Copy", "file_copy", () => EditorUtility.Clipboard.Copy( value ) ).Enabled = !string.IsNullOrWhiteSpace( value );
		menu.AddOption( "Paste", "content_paste", Paste ).Enabled = slot.IsEditable;
		menu.AddSeparator();
		menu.AddOption( "Reset to Default", "backspace", () => Set( null ) ).Enabled = value is not null && slot.IsEditable;

		menu.Closed += _ => { if ( _menu == menu ) _menu = null; menu.Delete( true ); };
		menu.Open( this, Popup.PositionMode.UnderMouse );
	}

	/// <summary>An image's path, or a colour as a material writes one.</summary>
	void Paste()
	{
		var text = EditorUtility.Clipboard.Paste()?.Trim();
		if ( string.IsNullOrEmpty( text ) ) return;

		if ( MaterialDocument.IsVector( text ) )
			Set( text );
		else if ( AssetSystem.FindByPath( text ) is { } asset && IsImage( asset ) )
			Set( asset.RelativePath );
	}

	static bool IsImage( Asset asset ) => asset.AssetType == AssetType.ImageFile || asset.AssetType == AssetType.Texture;

	// A file dragged in from the OS or the asset browser
	protected override void OnDrop( PanelEvent e )
	{
		if ( e is not DropEvent drop ) return;

		var asset = drop.Files.Select( AssetSystem.FindByPath ).FirstOrDefault( x => x is not null && IsImage( x ) );
		SetClass( "drop-target", asset is not null && !drop.IsDrop );

		if ( asset is null ) return;

		drop.Action = Sandbox.UI.DropAction.Copy;
		drop.StopPropagation();

		if ( drop.IsDrop ) Set( asset.RelativePath );
	}

	protected override void OnDragLeave( PanelEvent e )
	{
		SetClass( "drop-target", false );
	}

	void Set( string value )
	{
		if ( Slot is not { IsEditable: true } slot ) return;
		slot.SetRaw( value?.Replace( '\\', '/' ) );
	}

	public override void OnDeleted()
	{
		_menu?.Delete( true );
		base.OnDeleted();
	}
}

/// <summary>
/// A material's input texture as the texture picker edits it: a <see cref="Texture"/>, where the material holds an
/// image's path or a colour. The picker sets textures as the user tries things and once more when they apply; what a
/// material can hold of one is written back:
/// <list type="bullet">
/// <item>an image or texture file as it is: its path;</item>
/// <item>a colour: the colour, as a material writes one in place of an image;</item>
/// <item>anything else that's generated (a gradient, noise, text, an image with adjustments): a PNG of it, written beside
/// the material when the user applies it. A material has no way to hold the generator itself.</item>
/// </list>
/// Tries write no undo step; applying writes one, from the value the picker opened on.
/// </summary>
internal sealed class MaterialTextureValue : SerializedProperty
{
	readonly MaterialProperty _slot;
	readonly Edits _edits;
	readonly string _openRaw;
	Texture _openTexture;
	bool _openMade;
	string _setRaw;
	Texture _setTexture;

	public MaterialTextureValue( MaterialProperty slot )
	{
		_slot = slot;
		_openRaw = slot.Raw;
		_edits = new Edits( this );
	}

	/// <summary>The sources a material can take a texture from: a render texture only exists while the game runs.</summary>
	public static bool CanHold( Type generator ) => !generator.IsAssignableTo( typeof( RenderTextureAssetGenerator ) );

	public override SerializedObject Parent => _edits;
	public override bool IsProperty => true;
	public override string Name => _slot.Name;
	public override string DisplayName => _slot.DisplayName;
	public override string Description => _slot.Description;
	public override string GroupName => _slot.GroupName;
	public override Type PropertyType => typeof( Texture );
	public override bool IsEditable => _slot.IsEditable;

	/// <summary>False once the sheet the slot was on is gone (an undo, another shader): the picker closes itself.</summary>
	public override bool IsValid => _slot.IsCurrent;

	Texture OpenTexture
	{
		get
		{
			if ( !_openMade )
			{
				_openMade = true;
				_openTexture = Make( _openRaw );
			}

			return _openTexture;
		}
	}

	public override T GetValue<T>( T defaultValue = default )
	{
		var raw = _slot.Raw;
		var texture = raw == _openRaw ? OpenTexture
			: raw == _setRaw ? _setTexture
			: Make( raw );

		return texture is T typed ? typed : defaultValue;
	}

	public override void SetValue<T>( T value )
	{
		if ( !IsValid ) return;

		var texture = value as Texture;
		string raw;

		// Back to what it was, exactly as the material had it
		if ( ReferenceEquals( texture, OpenTexture ) )
			raw = _openRaw;
		else if ( !TryWrite( texture, _edits.Committing, out raw ) )
			return;

		_setRaw = raw;
		_setTexture = texture;
		_slot.SetRaw( raw, _edits.Committing );
	}

	/// <summary>The texture a material's value stands for, with the generator the picker opens on.</summary>
	static Texture Make( string raw )
	{
		if ( string.IsNullOrWhiteSpace( raw ) ) return null;

		try
		{
			if ( MaterialDocument.IsVector( raw ) )
			{
				var vector = MaterialDocument.ParseVector( raw );
				return new ColorTextureGenerator { Color = new Color( vector.x, vector.y, vector.z, 1 ) }.Create( ResourceGenerator.Options.Default );
			}

			return new ImageFileGenerator { FilePath = raw }.Create( ResourceGenerator.Options.Default );
		}
		catch ( Exception e ) when ( e is IOException or InvalidOperationException or ArgumentException )
		{
			return null;
		}
	}

	/// <summary>
	/// A texture as the material writes it. False for one that would have to be written to a file while the user is
	/// still trying things: that's done once, when they apply.
	/// </summary>
	bool TryWrite( Texture texture, bool committing, out string raw )
	{
		raw = null;
		if ( texture is null || !texture.IsValid() ) return true;

		var generator = texture.EmbeddedResource is { } embedded ? ResourceGenerator.Create<Texture>( embedded ) : null;

		switch ( generator )
		{
			case ColorTextureGenerator color:
				raw = MaterialDocument.FormatColor( color.Color, false );
				return true;

			case ImageFileGenerator image when IsUnadjusted( image ):
				raw = FilePath( image.FilePath );
				return raw is not null;

			case null:
				// A compiled texture asset, which has no generator
				raw = FilePath( texture.ResourcePath );
				return raw is not null;

			default:
				if ( !committing ) return false;
				raw = WriteImage( texture, generator );
				return raw is not null;
		}
	}

	static string FilePath( string path )
	{
		if ( string.IsNullOrWhiteSpace( path ) ) return null;

		path = path.Replace( '\\', '/' );
		return path.EndsWith( ".vtex_c", StringComparison.OrdinalIgnoreCase ) ? path[..^2] : path;
	}

	/// <summary>An image file with none of the generator's adjustments, which the material can name as it is.</summary>
	static bool IsUnadjusted( ImageFileGenerator image )
	{
		if ( string.IsNullOrWhiteSpace( image.FilePath ) ) return false;

		var plain = new ImageFileGenerator { FilePath = image.FilePath };
		return Json.ToNode( image )?.ToJsonString() == Json.ToNode( plain )?.ToJsonString();
	}

	/// <summary>
	/// Write a generated texture as a PNG beside the material and give its path. The file is named after the material,
	/// the input and what generated it, so each thing applied keeps its own file and an undo finds the one it had.
	/// </summary>
	string WriteImage( Texture texture, ResourceGenerator<Texture> generator )
	{
		var material = AssetSystem.FindByPath( _slot.MaterialPath );
		if ( material?.AbsolutePath is not { Length: > 0 } absolute || material.RelativePath is not { Length: > 0 } relative )
			return null;

		var input = _slot.Name.StartsWith( "Texture", StringComparison.OrdinalIgnoreCase ) && _slot.Name.Length > 7 ? _slot.Name[7..] : _slot.Name;
		var settings = $"{generator.GetType().FullName}{Json.ToNode( generator )?.ToJsonString()}";
		var file = $"{Path.GetFileNameWithoutExtension( absolute )}_{input.ToLowerInvariant()}_generated_{Fnv1a( settings ):x8}.png";

		try
		{
			using var bitmap = texture.GetBitmap( 0 );
			if ( bitmap is null ) return null;

			var path = Path.Combine( Path.GetDirectoryName( absolute ), file );
			File.WriteAllBytes( path, bitmap.ToPng() );
			AssetSystem.RegisterFile( path );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or InvalidOperationException )
		{
			Log.Warning( $"Couldn't write {file} for {_slot.DisplayName}: {e.Message}" );
			return null;
		}

		var folder = Path.GetDirectoryName( relative )?.Replace( '\\', '/' );
		return string.IsNullOrEmpty( folder ) ? file : $"{folder}/{file}";
	}

	static uint Fnv1a( string text )
	{
		var hash = 2166136261u;
		foreach ( var c in text )
		{
			hash ^= c;
			hash *= 16777619u;
		}

		return hash;
	}

	/// <summary>Stands as the property's parent so the picker's apply (a start and finish around the set) is told from its tries.</summary>
	sealed class Edits : SerializedObject
	{
		public bool Committing { get; private set; }

		public override string TypeName => "Material";
		public override string TypeTitle => "Material";

		public Edits( MaterialTextureValue property )
		{
			PropertyList = [property];
		}

		public override void NoteStartEdit( SerializedProperty childProperty )
		{
			Committing = true;
			base.NoteStartEdit( childProperty );
		}

		public override void NoteFinishEdit( SerializedProperty childProperty )
		{
			Committing = false;
			base.NoteFinishEdit( childProperty );
		}
	}
}
