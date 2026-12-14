using Sandbox.UI;
using Sandbox.UI.Construct;
using PanelButton = Sandbox.UI.Button;

namespace Editor.MaterialEditor;

/// <summary>
/// The material on a shape, lit, in a scene of its own. Drag to orbit, wheel to zoom.
/// </summary>
internal sealed class MaterialPreview : Panel
{
	const string ShapeCookie = "MaterialEditor.PreviewShape";

	static readonly (string Name, string Icon, string Model)[] s_shapes =
	[
		("Sphere", "circle", "models/dev/sphere.vmdl"),
		("Box", "crop_square", "models/dev/box.vmdl"),
		("Plane", "check_box_outline_blank", "models/dev/plane.vmdl"),
	];

	readonly MaterialSceneView _view;
	readonly Dictionary<string, PanelButton> _shapeButtons = [];

	Scene _scene;
	CameraComponent _camera;
	SkyBox2D _sky;
	ModelRenderer _renderer;
	Material _material;
	string _shape;

	float _sceneTime;
	float _distance = 180;
	Vector2 _angles = new( 145, 18 );
	bool _orbiting;

	public MaterialPreview()
	{
		AddClass( "material-preview" );

		CreateScene();

		var toolbar = Add.Panel( "material-preview-toolbar" );
		foreach ( var shape in s_shapes )
		{
			var button = toolbar.AddChild( new PanelButton( null, shape.Icon, "iconbutton compact", () => SetShape( shape.Name ) ) );
			button.Tooltip = shape.Name;
			_shapeButtons[shape.Name] = button;
		}

		_view = AddChild( new MaterialSceneView( this ) );
		_view.RenderScene = _scene;
		EditorUtility.ConfigureScenePreview( _view, null );

		SetShape( EditorCookie.Get( ShapeCookie, s_shapes[0].Name ) );
	}

	void CreateScene()
	{
		_scene = Scene.CreateEditorScene();
		_scene.Name = "Material Preview";

		using ( _scene.Push() )
		{
			_camera = new GameObject( true, "camera" ).AddComponent<CameraComponent>();
			_camera.ZNear = 1;
			_camera.ZFar = 10000;
			_camera.FieldOfView = 30;
			_camera.BackgroundColor = new Color( 0.08f, 0.08f, 0.09f );

			var ambient = new GameObject( true, "ambient" ).AddComponent<AmbientLight>();
			ambient.Color = Color.White * 0.25f;

			var sun = new GameObject( true, "sun" );
			sun.WorldRotation = new Angles( 50, 110, 0 );
			var light = sun.AddComponent<DirectionalLight>();
			light.LightColor = Color.White * 1.6f;
			light.SkyColor = Color.White * 0.2f;

			var envmap = new GameObject( true, "envmap" ).AddComponent<EnvmapProbe>();
			envmap.Mode = EnvmapProbe.EnvmapProbeMode.CustomTexture;
			envmap.Texture = Texture.Load( "textures/cubemaps/default2.vtex" );
			envmap.Bounds = BBox.FromPositionAndSize( Vector3.Zero, 100000 );

			// Only a sky material shows here, in place of the shape
			_sky = new GameObject( true, "sky" ).AddComponent<SkyBox2D>();
			_sky.Enabled = false;

			_renderer = new GameObject( true, "shape" ).AddComponent<ModelRenderer>();
		}
	}

	public void SetMaterial( Material material )
	{
		_material = material;
		Apply();
	}

	/// <summary>
	/// The material was compiled again. What draws it has to be given it again: an object keeps how its material was
	/// drawn when it was set (opaque or translucent), and one that changed under it stops drawing.
	/// </summary>
	public void MaterialReloaded()
	{
		if ( !_renderer.IsValid() ) return;

		_renderer.MaterialOverride = null;
		Apply();
	}

	void SetShape( string name )
	{
		var shape = s_shapes.FirstOrDefault( x => x.Name == name );
		if ( shape.Name is null ) shape = s_shapes[0];

		_shape = shape.Name;
		EditorCookie.Set( ShapeCookie, _shape );

		foreach ( var (key, button) in _shapeButtons )
			button.SetClass( "active", key == _shape );

		if ( _renderer.IsValid() )
			_renderer.Model = Model.Load( shape.Model );

		Apply();
	}

	void Apply()
	{
		if ( !_renderer.IsValid() ) return;

		var isSky = _material is not null && _material.Flags.IsSky;
		_renderer.Enabled = !isSky;
		_renderer.MaterialOverride = isSky ? null : _material;

		_sky.Enabled = isSky;
		if ( isSky ) _sky.SkyMaterial = _material;
	}

	public override void Tick()
	{
		base.Tick();

		if ( !_scene.IsValid() || !_camera.IsValid() || !_view.IsValid() )
			return;

		var size = _view.Box.RectInner.Size;
		if ( size.x <= 0 || size.y <= 0 )
			return;

		_camera.CustomSize = size;

		if ( _sky.IsValid() && _sky.Enabled )
		{
			// Looking out at a sky, from inside it
			_camera.FieldOfView = 90;
			_camera.WorldPosition = Vector3.Zero;
			_camera.WorldRotation = new Angles( -_angles.y, -_angles.x, 0 );
		}
		else
		{
			var bounds = _renderer.IsValid() && _renderer.Model is { IsError: false } model ? model.RenderBounds : BBox.FromPositionAndSize( Vector3.Zero, 64 );
			_camera.FieldOfView = 30;
			_camera.WorldRotation = new Angles( _angles.y, -_angles.x, 0 );
			_camera.WorldPosition = bounds.Center + _camera.WorldRotation.Backward * _distance * (bounds.Size.Length / 110.0f).Clamp( 0.1f, 100 );
		}

		using ( _scene.Push() )
		{
			_scene.EditorTick( _sceneTime += RealTime.Delta, RealTime.Delta );
		}
	}

	internal void OnViewMouseDown( MousePanelEvent e )
	{
		if ( e.MouseButton is not (MouseButtons.Left or MouseButtons.Right) ) return;
		_orbiting = true;
		_view.SetMouseCapture( true );
	}

	internal void OnViewMouseUp( MousePanelEvent e ) => CancelViewInput();

	internal void OnViewMouseMove( MousePanelEvent e )
	{
		if ( !_orbiting ) return;

		var delta = e.MouseDelta;
		_angles.x += delta.x * 0.4f;
		_angles.y = (_angles.y + delta.y * 0.4f).Clamp( -89, 89 );
	}

	internal void OnViewMouseWheel( Vector2 value )
	{
		_distance = (_distance * (1 + value.y * 0.1f)).Clamp( 60, 1200 );
	}

	internal void CancelViewInput()
	{
		if ( !_orbiting ) return;
		_orbiting = false;
		_view?.SetMouseCapture( false );
	}

	public override void OnDeleted()
	{
		base.OnDeleted();
		CancelViewInput();
		_scene?.Destroy();
		_scene = null;
	}
}

// The preview ticks its scene itself, so this only renders it
internal sealed class MaterialSceneView : ScenePanel
{
	readonly MaterialPreview _preview;

	public MaterialSceneView( MaterialPreview preview )
	{
		_preview = preview;
		AddClass( "material-view" );
		AcceptsFocus = true;
		CanDragScroll = false;
		Style.PointerEvents = PointerEvents.All;
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		Focus();
		_preview.OnViewMouseDown( e );
		e.StopPropagation();
	}

	protected override void OnMouseUp( MousePanelEvent e )
	{
		_preview.OnViewMouseUp( e );
		e.StopPropagation();
	}

	protected override void OnMouseMove( MousePanelEvent e ) => _preview.OnViewMouseMove( e );

	protected override void OnBlur( PanelEvent e ) => _preview.CancelViewInput();

	public override void OnMouseWheel( Vector2 value ) => _preview.OnViewMouseWheel( value );
}
