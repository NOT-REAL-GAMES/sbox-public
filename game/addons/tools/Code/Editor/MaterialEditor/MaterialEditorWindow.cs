using Editor.ModelDoc;
using Sandbox.UI.Construct;
using System.IO;
using PanelControlSheet = Sandbox.UI.ControlSheet;
using PanelLabel = Sandbox.UI.Label;
using PanelMenu = Sandbox.UI.Menu;

namespace Editor.MaterialEditor;

/// <summary>
/// The material editor: a material's shader, features and values on a property sheet beside a lit preview. Edits compile
/// in memory as they're made, so the preview (and everything else showing the material) follows them; nothing reaches the
/// file until it's saved.
/// </summary>
[EditorApp( "Material Editor", "insert_photo", "For editing materials" )]
public sealed class MaterialEditorWindow : Panel, IAssetEditor, AssetSystem.IEventListener
{
	const string LayoutCookie = "MaterialEditor.PanelLayout";
	const string StyleSheetPath = "/styles/materialeditor.scss";

	// How long values rest before the preview compiles them
	const float PreviewDelay = 0.12f;

	// Edits to one value this close together undo as one
	const float UndoMergeTime = 0.75f;

	const string NewMaterialText = "Layer0\n{\n\tshader \"" + MaterialDocument.DefaultShader + "\"\n}\n";

	readonly PanelWindow _window;
	readonly List<MaterialDocument> _undo = [];
	readonly List<MaterialDocument> _redo = [];

	Asset _asset;
	string _editorKey;
	string _sourcePath;
	MaterialDocument _document;
	MaterialShaderDescription _description;
	MaterialSerializedObject _serialized;
	string _savedText;
	string _previewedText;
	string _describedState;
	string _lastEdited;
	RealTimeSince _sinceEdit;
	bool _previewPending;
	bool _rebuildPending;
	bool _previewCompiled;
	DateTime _previewStamp;
	RealTimeSince _sincePreviewChecked;

	Sandbox.UI.MenuBar _menuBar;
	PanelMenu _undoOption;
	PanelMenu _redoOption;
	DockHost _docks;
	string _defaultLayout;
	MaterialPreview _preview;
	Panel _properties;
	Panel _sheetCanvas;
	PanelLabel _problem;
	Sandbox.UI.StatusBar _statusBar;
	PanelLabel _shaderLabel;

	public bool CanOpenMultipleAssets => false;

	bool IsDirty => _document is not null && CurrentText() != _savedText;

	// EditorApp opens panel apps through this by reflection
	public static void Open() => Create();

	[EditorForAssetType( "vmat" )]
	public static void OpenAsset( Asset asset )
	{
		var editor = Create();
		editor.AssetOpen( asset );

		editor._editorKey = asset.AbsolutePath ?? asset.Name;
		IAssetEditor.OpenSingleEditors[editor._editorKey] = editor;
	}

	static MaterialEditorWindow Create()
	{
		var window = new PanelWindow( "Material Editor", new Vector2( 1100, 760 ), null, borderless: true ) { MinSize = new Vector2( 640, 420 ) };
		var editor = new MaterialEditorWindow( window ) { Parent = window.Root };
		window.MoveToCenter();
		window.Focus();
		return editor;
	}

	MaterialEditorWindow( PanelWindow window )
	{
		_window = window;
		StyleSheet.Load( StyleSheetPath );

		// The model editor's chrome, dialogs and controls, with our own panels on top
		AddClass( "editor-window modeldoc material-editor" );
		AddClass( ModelDocDialog.HostClass );
		AcceptsFocus = true;

		_menuBar = AddChild( new PanelWindowTitleBar( window ) { Icon = "insert_photo" } ).MenuBar;
		BuildMenus();
		CreateDocks();

		_statusBar = AddChild( new Sandbox.UI.StatusBar() );
		_shaderLabel = _statusBar.AddRight( new PanelLabel( "" ) );
		_shaderLabel.AddClass( "status-field" );

		_window.OnCloseRequested = CanClose;
		EditorEvent.Register( this );
		RefreshUi();
	}

	//
	// Opening
	//

	public void AssetOpen( Asset asset )
	{
		if ( asset is null )
			return;

		DiscardPreview();

		_asset = asset;
		_sourcePath = asset.GetSourceFile( true );
		_undo.Clear();
		_redo.Clear();

		if ( string.IsNullOrWhiteSpace( _sourcePath ) || !File.Exists( _sourcePath ) )
		{
			// Compiled only (a mounted or downloaded material): there's nothing to edit, but it can be looked at
			_sourcePath = null;
			_document = null;
			_description = null;
			_savedText = null;
			_preview.SetMaterial( Material.Load( asset.Path ) );
			RebuildSheet();
			RefreshUi();
			SetStatus( "This material has no source file, so it can't be edited.", 0 );
			return;
		}

		if ( !LoadSource() )
			return;

		_preview.SetMaterial( Material.Load( asset.Path ) );
		SetStatus( $"Opened {asset.RelativePath}" );
	}

	bool LoadSource()
	{
		string text;
		try
		{
			text = File.ReadAllText( _sourcePath );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			SetStatus( $"Couldn't read {_sourcePath}: {e.Message}", 0 );
			return false;
		}

		_document = MaterialDocument.Parse( text );
		_describedState = null;
		Describe();

		// What a save would write now is the clean state: opening a material and closing it again asks nothing
		_savedText = CurrentText();
		_previewedText = _savedText;
		_previewPending = false;

		RebuildSheet();
		RefreshUi();
		return true;
	}

	void IAssetEditor.SelectMember( string memberName ) { }

	void AssetSystem.IEventListener.OnAssetChanged( Asset asset )
	{
		if ( asset != _asset || _sourcePath is null || _document is null )
			return;

		// Whatever compiled it, the preview has to pick the material up again. Our own preview compiles and saves come
		// through here too
		_preview?.MaterialReloaded();

		string onDisk;
		try
		{
			onDisk = File.Exists( _sourcePath ) ? File.ReadAllText( _sourcePath ) : null;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return;
		}

		if ( onDisk is null )
			return;

		var disk = MaterialDocument.Parse( onDisk );
		if ( disk.ToText( _description ) == _savedText )
			return;

		if ( IsDirty )
		{
			SetStatus( "The material changed on disk. Save to keep your edits, or reopen it to take the file's.", 0 );
			return;
		}

		_undo.Clear();
		_redo.Clear();
		LoadSource();
		SetStatus( "Reloaded: the material changed on disk." );
	}

	//
	// The shader's description and the sheet made from it
	//

	string CurrentText() => _document?.ToText( _description );

	/// <summary>
	/// Read the shader for the material's features. Whether what it offers changed: another shader, or a feature that
	/// brings other variables with it.
	/// </summary>
	bool Describe()
	{
		var features = _document.Features;
		var state = $"{_document.Shader}|{string.Join( ';', features.OrderBy( x => x.Key, StringComparer.OrdinalIgnoreCase ).Select( x => $"{x.Key}={x.Value}" ) )}";
		if ( state == _describedState && _description is not null )
			return false;

		_describedState = state;

		var before = Signature( _description );
		_description = MaterialShaderDescription.Describe( _document.Shader, features, _sourcePath );
		return Signature( _description ) != before;
	}

	static string Signature( MaterialShaderDescription description )
	{
		if ( description is null ) return "";
		return $"{description.Shader}|{description.Error}|{string.Join( ',', description.Features.Select( x => $"{x.Name}:{x.Min}:{x.Max}:{x.Hidden}" ) )}|{string.Join( ',', description.Variables.Select( x => $"{x.Name}:{x.Kind}:{x.Components}:{x.Group}" ) )}";
	}

	void RebuildSheet()
	{
		_rebuildPending = false;
		var scroll = _sheetCanvas.ScrollOffset;
		_sheetCanvas.DeleteChildren( true );

		// A texture picker still open on the old sheet closes itself
		if ( _serialized is not null ) _serialized.Retired = true;
		_serialized = null;

		if ( _document is null )
		{
			_problem.Text = _asset is null ? "Open a material to edit it: File, Open." : "This material has no source file, so it can't be edited.";
			_problem.SetClass( "hidden", false );
			return;
		}

		_problem.Text = _description?.Error ?? "";
		_problem.SetClass( "hidden", _description?.Error is null );

		_serialized = new MaterialSerializedObject( _document, _description, _sourcePath )
		{
			Changing = OnChanging,
			Changed = OnChanged,
			Tried = OnTried,
		};

		var sheet = _sheetCanvas.AddChild( new PanelControlSheet { Target = _serialized.ToList() } );
		sheet.Tick();
		_sheetCanvas.ScrollOffset = scroll;
	}

	//
	// Edits
	//

	void OnChanging( MaterialProperty property )
	{
		// A drag on a slider or a colour arrives as many sets of one value
		if ( _lastEdited == property.Name && _sinceEdit < UndoMergeTime && _undo.Count > 0 )
			return;

		PushUndo();
	}

	void PushUndo()
	{
		_undo.Add( _document.Clone() );
		_redo.Clear();

		if ( _undo.Count > 200 )
			_undo.RemoveAt( 0 );
	}

	void OnChanged( MaterialProperty property )
	{
		_lastEdited = property.Name;
		_sinceEdit = 0;

		if ( property.Feature is not null )
			SettleFeatures( property );

		AfterEdit( property.Feature is not null || property.IsShader );
	}

	/// <summary>A picker previewing a value: shown, but no undo step, and the next real edit of the property gets its own.</summary>
	void OnTried( MaterialProperty property )
	{
		_lastEdited = null;
		AfterEdit( false );
	}

	/// <summary>
	/// After any change to the document: read the shader again if what it offers could have changed, show it, and
	/// let the preview catch up.
	/// </summary>
	void AfterEdit( bool describe )
	{
		// Not from inside the edit: the control that made it is still running
		if ( describe && Describe() )
			_rebuildPending = true;

		_previewPending = true;
		_sinceEdit = 0;
		RefreshUi();
	}

	/// <summary>
	/// Keep the features within the shader's rules after one was changed, the changed one winning: turning on a feature
	/// turns off the ones it can't go with and turns on what it requires. Whatever the rules still refuse is cleared.
	/// </summary>
	void SettleFeatures( MaterialProperty changed )
	{
		var name = changed.Name;
		var features = _document.Features;
		bool IsSet( (string Feature, int Value) x ) => features.TryGetValue( x.Feature, out var v ) && (x.Value == -1 ? v != 0 : v == x.Value);
		string notice = null;

		void Set( string feature, int value )
		{
			features[feature] = value;
			_document.Set( feature, value == 0 ? null : MaterialDocument.Format( value ) );
		}

		// The changed feature wins, and so does whatever it turns on in turn
		var winners = new List<string>();
		if ( features.GetValueOrDefault( name ) != 0 ) winners.Add( name );

		for ( var i = 0; i < winners.Count; i++ )
		{
			var winner = winners[i];
			bool IsWinner( (string Feature, int Value) x ) => winners.Contains( x.Feature, StringComparer.OrdinalIgnoreCase );

			foreach ( var rule in _description.Rules )
			{
				if ( rule.Kind == "Allow" && rule.Features.Any( x => x.Feature.Equals( winner, StringComparison.OrdinalIgnoreCase ) ) )
				{
					foreach ( var other in rule.Features.Where( x => !IsWinner( x ) ) )
					{
						if ( rule.Features.Count( IsSet ) <= rule.Count ) break;
						if ( !IsSet( other ) ) continue;

						Set( other.Feature, 0 );
						notice = rule.Message;
					}
				}
				else if ( rule.Kind != "Allow" && rule.Features.Count > 1 && rule.Features[0].Feature.Equals( winner, StringComparison.OrdinalIgnoreCase ) && IsSet( rule.Features[0] ) )
				{
					foreach ( var needed in rule.Features.Skip( 1 ) )
					{
						if ( rule.Features.Skip( 1 ).Count( IsSet ) >= rule.Count ) break;
						if ( IsSet( needed ) ) continue;

						Set( needed.Feature, needed.Value == -1 ? 1 : needed.Value );
						if ( !IsWinner( needed ) ) winners.Add( needed.Feature );
						notice = rule.Message;
					}
				}
			}
		}

		// The shader's own reading of the rules has the last word
		_describedState = null;
		var applied = MaterialShaderDescription.Describe( _document.Shader, features, _sourcePath ).AppliedFeatures;
		foreach ( var (feature, value) in features.ToArray() )
		{
			if ( !applied.TryGetValue( feature, out var allowed ) || allowed == value ) continue;

			Set( feature, allowed );
			notice ??= _description.Rules.FirstOrDefault( x => x.Features.Any( y => y.Feature.Equals( feature, StringComparison.OrdinalIgnoreCase ) ) )?.Message;
		}

		if ( !string.IsNullOrWhiteSpace( notice ) )
			SetStatus( notice );
	}

	void Undo() => Step( _undo, _redo, "Undo" );

	void Redo() => Step( _redo, _undo, "Redo" );

	void Step( List<MaterialDocument> from, List<MaterialDocument> to, string what )
	{
		if ( _document is null || from.Count == 0 )
			return;

		to.Add( _document.Clone() );
		_document = from[^1];
		from.RemoveAt( from.Count - 1 );
		_lastEdited = null;

		// The sheet's properties hold the document they were made for
		_describedState = null;
		Describe();
		RebuildSheet();

		_previewPending = true;
		_sinceEdit = PreviewDelay;
		RefreshUi();
		SetStatus( what );
	}

	//
	// Preview
	//

	public override void Tick()
	{
		base.Tick();

		if ( _rebuildPending )
		{
			_rebuildPending = false;
			RebuildSheet();
		}

		if ( _previewPending && _sinceEdit >= PreviewDelay )
			UpdatePreview();
		else if ( _previewCompiled && !_previewPending && _sincePreviewChecked > 0.5f )
			KeepPreview();
	}

	/// <summary>
	/// The asset system compiles the material from its file whenever it finds reason to (a texture it uses changed, say),
	/// which puts the saved material back under an unsaved one. When that's happened, compile what's being edited again.
	/// </summary>
	void KeepPreview()
	{
		_sincePreviewChecked = 0;
		if ( _asset is null || CompiledStamp() == _previewStamp )
			return;

		_previewedText = null;
		UpdatePreview();
	}

	DateTime CompiledStamp()
	{
		try
		{
			return _asset?.GetCompiledFile( true ) is { Length: > 0 } file && File.Exists( file ) ? File.GetLastWriteTimeUtc( file ) : default;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return default;
		}
	}

	/// <summary>Compile the material as it stands: what's loaded of it follows, the source file doesn't change.</summary>
	void UpdatePreview()
	{
		_previewPending = false;

		if ( _asset is null || _document is null )
			return;

		var text = CurrentText();
		if ( text == _previewedText )
			return;

		_previewedText = text;

		if ( text == _savedText && _previewCompiled )
		{
			DiscardPreview();
			return;
		}

		_previewCompiled = true;
		if ( !MaterialPreviewCompile.Compile( _asset, text ) )
			SetStatus( "The material didn't compile for the preview. The console says why.", 0 );

		_previewStamp = CompiledStamp();
		_sincePreviewChecked = 0;

		_preview.MaterialReloaded();
	}

	/// <summary>Put the material back to what its file says.</summary>
	void DiscardPreview()
	{
		if ( !_previewCompiled || _asset is null )
			return;

		_previewCompiled = false;
		MaterialPreviewCompile.Restore( _asset );
		_preview?.MaterialReloaded();
	}

	//
	// Saving
	//

	bool Save()
	{
		if ( _document is null || _sourcePath is null )
			return false;

		var text = CurrentText();
		try
		{
			File.WriteAllText( _sourcePath, text );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			SetStatus( $"Couldn't save {_sourcePath}: {e.Message}", 0 );
			return false;
		}

		_savedText = text;
		_previewedText = text;
		_previewPending = false;

		// The file is the material again
		_previewCompiled = false;
		var compiled = MaterialPreviewCompile.Restore( _asset );
		_preview.MaterialReloaded();

		RefreshUi();
		SetStatus( compiled ? $"Saved {Path.GetFileName( _sourcePath )}" : $"Saved {Path.GetFileName( _sourcePath )}, but it didn't compile. The console says why.", compiled ? 5 : 0 );
		return true;
	}

	async void NewMaterial()
	{
		var folder = _sourcePath is not null ? Path.GetDirectoryName( _sourcePath ) : Project.Current?.GetAssetsPath();
		if ( await _window.PickSaveFile( Path.Combine( folder ?? "", "new_material.vmat" ), "Material|vmat" ) is not { } picked )
			return;

		var path = Path.GetFullPath( Path.HasExtension( picked ) ? picked : picked + ".vmat" );
		try
		{
			File.WriteAllText( path, NewMaterialText );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			SetStatus( $"Couldn't create {path}: {e.Message}", 0 );
			return;
		}

		OpenFile( path );
	}

	async void OpenMaterial()
	{
		var folder = _sourcePath is not null ? Path.GetDirectoryName( _sourcePath ) : Project.Current?.GetAssetsPath();
		if ( await _window.PickOpenFile( folder, "Material|vmat" ) is not { } path )
			return;

		OpenFile( path );
	}

	/// <summary>Open a material file: here when this window has none, else in a window of its own.</summary>
	void OpenFile( string path )
	{
		var asset = AssetSystem.FindByPath( path ) ?? AssetSystem.RegisterFile( path );
		if ( asset is null || asset.AssetType != AssetType.Material )
		{
			SetStatus( "Materials are opened from a project's Assets folder." );
			return;
		}

		if ( !IsValid || _asset is not null )
		{
			IAssetEditor.OpenInEditor( asset, out _ );
			return;
		}

		AssetOpen( asset );
		_editorKey = asset.AbsolutePath ?? asset.Name;
		IAssetEditor.OpenSingleEditors[_editorKey] = this;
	}

	void Revert()
	{
		if ( _document is null || !IsDirty )
			return;

		ModelDocDialog.Confirm( this, "Revert Material", "Discard every change since the material was last saved?", "Cancel",
			("Revert", () =>
			{
				PushUndo();
				_document = MaterialDocument.Parse( _savedText );
				_describedState = null;
				Describe();
				RebuildSheet();
				_previewPending = true;
				_sinceEdit = PreviewDelay;
				RefreshUi();
			}
		) );
	}

	void OpenAssetLocation()
	{
		if ( !string.IsNullOrWhiteSpace( _asset?.AbsolutePath ) )
			EditorUtility.OpenFolder( _asset.AbsolutePath );
	}

	void OpenShader()
	{
		if ( _document is null )
			return;

		if ( AssetSystem.FindByPath( _document.Shader ) is { } shader )
			shader.OpenInEditor();
		else
			SetStatus( $"Couldn't find {_document.Shader}." );
	}

	//
	// Window
	//

	bool CanClose()
	{
		if ( !IsDirty )
		{
			DiscardPreview();
			return true;
		}

		ModelDocDialog.Confirm( this, "Save Material", "This material has unsaved changes. Would you like to save them before closing?", "Cancel",
			("No", DiscardAndClose), ("Yes", SaveAndClose) );

		return false;
	}

	void DiscardAndClose()
	{
		DiscardPreview();
		_window.Dispose();
	}

	void SaveAndClose()
	{
		if ( Save() )
			_window.Dispose();
	}

	void Close()
	{
		if ( CanClose() )
			_window.Dispose();
	}

	[EditorEvent.Hotload]
	void OnHotload()
	{
		_menuBar.DeleteChildren( true );
		BuildMenus();

		if ( _document is not null )
		{
			_describedState = null;
			Describe();
			RebuildSheet();
		}

		RefreshUi();
	}

	static PanelMenu Option( PanelMenu menu, string text, string icon, Action action, string shortcut = null )
	{
		var option = menu.AddOption( text, icon, action );
		option.Shortcut = shortcut;
		return option;
	}

	void BuildMenus()
	{
		var file = _menuBar.AddMenu( "File" );
		Option( file, "New...", "add", NewMaterial, "Ctrl+N" );
		Option( file, "Open...", "folder_open", OpenMaterial, "Ctrl+O" );
		file.AddSeparator();
		Option( file, "Save", "save", () => Save(), "Ctrl+S" );
		Option( file, "Revert", "history", Revert );
		file.AddSeparator();
		Option( file, "Open Asset Location", "folder", OpenAssetLocation );
		file.AddSeparator();
		Option( file, "Close", null, Close, "Ctrl+Q" );

		var edit = _menuBar.AddMenu( "Edit" );
		_undoOption = Option( edit, "Undo", "undo", Undo, "Ctrl+Z" );
		_redoOption = Option( edit, "Redo", "redo", Redo, "Ctrl+Y" );

		var asset = _menuBar.AddMenu( "Asset" );
		Option( asset, "Open Shader", "code", OpenShader );
		Option( asset, "Recompile", "refresh", () =>
		{
			if ( _asset is not null )
				SetStatus( _asset.Compile( true ) ? "Compiled." : "The material didn't compile. The console says why." );
		}, "F9" );

		var view = _menuBar.AddMenu( "View" );
		Option( view, "Reset Layout", "dashboard", () => _docks.RestoreState( _defaultLayout ) );
	}

	void CreateDocks()
	{
		_preview = new MaterialPreview();

		_properties = new Panel();
		_properties.AddClass( "material-properties" );
		_problem = _properties.Add.Label( "", "material-problem" );
		_sheetCanvas = _properties.Add.Panel( "material-sheet" );

		_docks = AddChild( new DockHost() );
		_docks.AddClass( "editor-dock-workspace" );
		_docks.Register( "preview", "Preview", _preview, canClose: false, icon: "insert_photo" );
		_docks.Register( "properties", "Material", _properties, canClose: false, icon: "tune" );

		_docks.Dock( "preview" );
		_docks.Dock( "properties", position: DockPosition.Right, fraction: 0.48f );
		_defaultLayout = _docks.State;

		if ( EditorCookie.Get( LayoutCookie, "" ) is { Length: > 0 } saved && !_docks.RestoreState( saved ) )
			_docks.RestoreState( _defaultLayout );
	}

	public override void OnButtonEvent( ButtonEvent e )
	{
		if ( e.Pressed && HandleShortcut( e ) )
		{
			e.StopPropagation = true;
			return;
		}

		base.OnButtonEvent( e );
	}

	bool HandleShortcut( ButtonEvent e )
	{
		if ( e.HasAlt )
			return false;

		if ( e.HasCtrl && e.HasShift )
		{
			if ( e.Button != "z" ) return false;
			Redo();
			return true;
		}

		if ( e.HasCtrl )
		{
			switch ( e.Button )
			{
				case "s": Save(); return true;
				case "z": Undo(); return true;
				case "y": Redo(); return true;
				case "n": NewMaterial(); return true;
				case "o": OpenMaterial(); return true;
				case "q": Close(); return true;
			}

			return false;
		}

		if ( e.HasShift || e.Button != "f9" || _asset is null )
			return false;

		SetStatus( _asset.Compile( true ) ? "Compiled." : "The material didn't compile. The console says why." );
		return true;
	}

	void SetStatus( string message, float seconds = 5 ) => _statusBar?.ShowMessage( message, seconds );

	void RefreshUi()
	{
		var name = _asset?.Name ?? "Material Editor";
		_window.Title = IsDirty ? $"{name} *" : name;

		if ( _asset is not null )
			_asset.HasUnsavedChanges = IsDirty;

		if ( _shaderLabel.IsValid() )
			_shaderLabel.Text = _document is null ? "" : _document.Shader;

		if ( _undoOption is not null ) _undoOption.Enabled = _undo.Count > 0;
		if ( _redoOption is not null ) _redoOption.Enabled = _redo.Count > 0;
	}

	public override void OnDeleted()
	{
		EditorEvent.Unregister( this );
		DiscardPreview();

		if ( _asset is not null )
			_asset.HasUnsavedChanges = false;

		if ( _docks is not null )
			EditorCookie.Set( LayoutCookie, _docks.State );

		if ( _editorKey is not null && IAssetEditor.OpenSingleEditors.GetValueOrDefault( _editorKey ) == this )
			IAssetEditor.OpenSingleEditors.Remove( _editorKey );

		base.OnDeleted();
	}
}
