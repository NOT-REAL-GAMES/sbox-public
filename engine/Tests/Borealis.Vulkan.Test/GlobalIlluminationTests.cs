using Borealis;
using Borealis.Backend;
using Sandbox;

namespace BorealisVulkanTests;

/// <summary>
/// Split Radiance Cascades on Borealis.Vulkan (<c>split_rc_cs</c>: probes placed from the depth chain, rays marched
/// through it and split into the cascades, merged and resolved into the texture forward shading reads), over the frames a
/// camera's light takes to settle.
/// </summary>
[TestClass]
[DoNotParallelize]
public class GlobalIlluminationTests : RenderGpuTest
{
	const int Width = 256, Height = 256;

	// Enough for the lit frame to feed the rays (the second frame on) and the probes' directions to fill
	const int Frames = 16;

	sealed class CameraStages : IRenderStages
	{
		public void Render( RenderStage stage, in StageTarget target ) { }
	}

	/// <summary>
	/// A red box on a grey floor under the sun, seen from the box's lit side: with the cascades, the floor beside the lit red
	/// face is redder than without, by the light the face bounces onto it, and what was in shadow isn't darker than the
	/// ambient light alone left it.
	/// </summary>
	[TestMethod]
	public void ALitWallColoursTheFloorBesideIt()
	{
		var with = Render( new GlobalIlluminationSettings { Enabled = true }, "on" );
		var without = Render( default, "off" );

		long redder = 0, changed = 0;
		for ( int i = 0; i < with.Length; i += 4 )
		{
			// The floor is grey, so red over blue is the box's light; the box's own pixels are red either way
			var tint = (with[i] - with[i + 2]) - (without[i] - without[i + 2]);
			var greyBefore = Math.Abs( without[i] - without[i + 2] ) < 8;
			if ( greyBefore && tint > 6 ) redder++;
			if ( Math.Abs( with[i] - without[i] ) + Math.Abs( with[i + 1] - without[i + 1] ) + Math.Abs( with[i + 2] - without[i + 2] ) > 6 ) changed++;
		}

		Assert.IsTrue( changed > Width * Height / 20, $"{changed} pixels lit differently with the cascades" );
		Assert.IsTrue( redder > Width * Height / 200, $"{redder} grey pixels redder with the cascades" );
	}

	/// <summary>A wall behind the camera can bounce sunlight onto the visible floor when the view traces the scene.</summary>
	[TestMethod]
	public void AnOffScreenWallColoursTheFloorWithRayQueries()
	{
		if ( !Device.SupportsRayQueries ) Assert.Inconclusive( "The Vulkan device does not support ray queries." );

		var settings = new GlobalIlluminationSettings { Enabled = true, Quality = 0 };
		var with = Render( settings, "offscreen-wall-ray-query", hiddenWall: true );
		var screen = Render( settings with { RayTracing = false }, "offscreen-wall-screen", hiddenWall: true );

		var redder = 0;
		for ( int i = 0; i < with.Length; i += 4 )
		{
			var tint = (with[i] - with[i + 2]) - (screen[i] - screen[i + 2]);
			if ( tint > 5 ) redder++;
		}

		Assert.IsTrue( redder > Width * Height / 200, $"{redder} visible pixels picked up the hidden wall's red bounce" );
	}

	/// <summary>
	/// A black wall behind the camera that glows green lights the visible floor when the view traces the scene: what a ray hits
	/// off screen adds the light it gives off.
	/// </summary>
	[TestMethod]
	public void AnOffScreenGlowingWallLightsTheFloorWithRayQueries()
	{
		if ( !Device.SupportsRayQueries ) Assert.Inconclusive( "The Vulkan device does not support ray queries." );

		// Green 4 as RGB9E5: exponent 18 (a step of 2^-6), 256 steps of green
		const uint Glow = (256u << 9) | (18u << 27);
		var settings = new GlobalIlluminationSettings { Enabled = true, Quality = 0 };
		var glowing = Render( settings, "offscreen-glowing-wall", hiddenWall: true, wall: (0, Glow) );
		var dark = Render( settings, "offscreen-dark-wall", hiddenWall: true, wall: (0, 0) );

		var greener = 0;
		for ( int i = 0; i < glowing.Length; i += 4 )
		{
			var tint = (glowing[i + 1] - glowing[i + 2]) - (dark[i + 1] - dark[i + 2]);
			if ( tint > 5 ) greener++;
		}

		Assert.IsTrue( greener > Width * Height / 200, $"{greener} visible pixels picked up the hidden wall's green glow" );
	}

	/// <summary>
	/// Off, the frame is the one a renderer that never had the cascades draws: nothing of them is left in a frame's shading.
	/// </summary>
	[TestMethod]
	public void OffLeavesTheFrameAlone()
	{
		var off = Render( default, "off-again" );
		var disabledWithOptions = Render( new GlobalIlluminationSettings { Enabled = false, Resolution = 1, ProbeSpacing = 4, Quality = 2 }, "off-options" );
		var differing = 0;
		for ( int i = 0; i < off.Length; i++ )
		{
			if ( Math.Abs( off[i] - disabledWithOptions[i] ) > 2 ) differing++;
		}

		Assert.IsTrue( differing < Width * Height / 1000, $"{differing} values differ between two frames without the cascades" );
	}

	/// <summary>
	/// The debug view of how much the cascades resolved draws as the surfaces' indirect light: most of the floor, whose rays
	/// end on screen, has most of its hemisphere resolved, so the frame differs from the lit one.
	/// </summary>
	[TestMethod]
	public void DebugViewShowsWhatWasResolved()
	{
		var lit = Render( new GlobalIlluminationSettings { Enabled = true }, "on-again" );
		var resolved = Render( new GlobalIlluminationSettings { Enabled = true, Debug = GlobalIlluminationDebug.Resolved }, "resolved" );
		var differing = 0;
		for ( int i = 0; i < lit.Length; i += 4 )
		{
			if ( Math.Abs( lit[i] - resolved[i] ) + Math.Abs( lit[i + 1] - resolved[i + 1] ) + Math.Abs( lit[i + 2] - resolved[i + 2] ) > 12 ) differing++;
		}

		Assert.IsTrue( differing > Width * Height / 20, $"{differing} pixels differ in the debug view" );
	}

	// wall: the hidden wall's albedo (RGB8) and the light it gives off (RGB9E5), as GlobalIlluminationSceneSystem packs them
	byte[] Render( GlobalIlluminationSettings settings, string name, bool hiddenWall = false, (uint Albedo, uint Emission)? wall = null )
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend ) { Illumination = settings };
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Global illumination test" );
			var world = new RenderWorld();

			// From the +X side and above, so the box's +X face and the floor beyond it are lit
			world.Lighting.SunDirection = new Vector3( -1, 0.2f, -0.8f ).Normal;
			world.Lighting.SunColor = hiddenWall ? new Color( 1.4f, 1.4f, 1.4f ) : new Color( 4, 4, 4 );
			world.Lighting.AmbientColor = new Color( 0.05f, 0.05f, 0.05f, 1 );
			world.Lighting.SunContactShadows = false;
			if ( !hiddenWall )
			{
				var red = backend.CreateMaterial( "Global illumination red", new Color( 1, 0.05f, 0.05f ) );
				world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, red ), Transform.Zero ) );
			}

			var grey = backend.CreateMaterial( "Global illumination grey", Color.Gray );
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, grey ), new Transform( new Vector3( 0, 0, -52.5f ), Rotation.Identity, new Vector3( 20, 20, 0.05f ) ) ) );

			// Looking at the box's +X and -Y faces. The clear colour is the sky the rays that leave the scene end on
			var view = new RenderView { Name = "Global illumination test", FieldOfView = 60, ZNear = 4, ZFar = 4000, Viewport = new Rect( 0, 0, Width, Height ), ClearColor = new Color( 0.05f, 0.05f, 0.05f ) };
			view.Rotation = Rotation.From( 35, 135, 0 );
			view.Position = -view.Rotation.Forward * 380;

			using var scene = hiddenWall ? backend.CreateRayTracingScene( [
				new Vector3( -360, -650, -50 ), new Vector3( -360, 650, -50 ), new Vector3( -360, 650, 350 ),
				new Vector3( -360, -650, -50 ), new Vector3( -360, 650, 350 ), new Vector3( -360, -650, 350 ),
			] ) : null;
			using var normals = hiddenWall ? new GpuBuffer<Vector4>( 2, name: "Global illumination wall normals" ) : null;
			// Each triangle's albedo and emission, a uint2 to the shader
			using var colors = hiddenWall ? new GpuBuffer<uint>( 4, name: "Global illumination wall colors" ) : null;
			if ( hiddenWall )
			{
				view.Rotation = Rotation.From( 35, 0, 0 );
				view.Position = new Vector3( -160, 0, 110 );
				normals.SetData( [new Vector4( 1, 0, 0, 0 ), new Vector4( 1, 0, 0, 0 )] );
				var (albedo, emission) = wall ?? (0xffu, 0u);
				colors.SetData( [albedo, emission, albedo, emission] );
				view.CameraAttributes = backend.CreateParameters();
				view.CameraAttributes.Set( "SplitRcRayTracingNormals", normals );
				view.CameraAttributes.Set( "SplitRcRayTracingColors", colors );
				view.GlobalIlluminationRayTracingScene = scene;
			}

			var stages = new CameraStages();
			for ( int frame = 0; frame < Frames; frame++ )
			{
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target, stages );
			}

			Device.WaitIdle();
			Assert.AreEqual( settings.Enabled, system.GlobalIllumination.Output is not null, "the cascades light the frame when they're on" );

			var (texture, layout) = BackendDevice.Unwrap( target.Color );
			var halfs = ReadBack( texture, layout );
			var rgba = new byte[Width * Height * 4];
			for ( int i = 0; i < rgba.Length; i++ )
			{
				var value = (float)BitConverter.ToHalf( halfs, i * 2 );
				Assert.IsFalse( float.IsNaN( value ), "the frame has no NaN" );
				rgba[i] = (byte)Math.Clamp( value * 255, 0, 255 );
			}

			Save( rgba, Width, Height, $"global-illumination-{name}" );
			return rgba;
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}
}
