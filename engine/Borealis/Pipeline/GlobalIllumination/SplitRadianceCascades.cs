using System.Runtime.InteropServices;

namespace Borealis;

/// <summary>
/// A view's indirect diffuse light by Split Radiance Cascades: sparse world-space radiance probes in four cascades, filled by
/// rays from the view's visible surfaces that are split into each cascade's interval, merged from the last cascade down,
/// and gathered at every pixel. After Freeman, Sannikov and Pitt-Francis, "Split Radiance Cascades: Real-Time Global
/// Illumination via Sparse Radiance Probes" (arXiv 2607.20384).
/// The passes are <c>passes/lighting/split_rc_cs.shader</c>'s, whose layout <see cref="SplitRcMath"/> mirrors. Rays use
/// the scene's geometry when available and the last lit frame for radiance from visible surfaces. The result's alpha
/// controls how much existing surface ambient light is kept where probe coverage is incomplete.
/// </summary>
internal sealed class SplitRadianceCascades : IDisposable
{
	// A pass over probes, slots or directions is dispatched this many threads wide (RcLinear in the shader), which keeps a
	// row's groups under the 65535 a dispatch can have
	const int LinearWidth = 65536;

	// Frames a probe outlives the last ray that used it
	const int MaxAge = 16;

	// Rays' worth of deposits a direction keeps from earlier frames (section 5.2), and the rays after which it takes no more
	// in a frame, which keeps its fixed point sums inside a word
	const int HistoryRays = 64;
	const int DepositLimit = 256;

	// How far a ray is traced through the scene's static geometry before it's taken to have left it
	const float SceneReach = 32768.0f;

	// Cascade 0's ray length over its probe spacing (t0, section 7), and where the next level of detail starts as a fraction
	// of the distance this one ends at (section 4.1)
	const float RayLength = 1.6f;
	const float LodOverlap = 0.9f;

	enum Pass
	{
		Reset,
		ClearHash,
		Maintain,
		InsertPixels,
		Allocate,
		CountPixels,
		InsertUp,
		CountUp,
		OffsetsTop,
		OffsetsDown,
		Trace,
		Merge,
		Irradiance,
		Resolve,
	}

	enum TraceBackend
	{
		Screen,
		Software,
		RayQuery,
	}

	static GpuMaterial Compute => RenderHost.Current.Device.PassMaterial( GpuPassMaterial.SplitRc );

	static readonly StringToken PassCombo = new( "D_PASS" );
	static readonly StringToken TraceBackendCombo = new( "D_TRACE_BACKEND" );
	static readonly StringToken ConstantsName = new( "SplitRcConstants" );
	static readonly StringToken HashName = new( "SplitRcHash" );
	static readonly StringToken ProbesName = new( "SplitRcProbes" );
	static readonly StringToken FreeName = new( "SplitRcFree" );
	static readonly StringToken AccumName = new( "SplitRcAccum" );
	static readonly StringToken MergedName = new( "SplitRcMerged" );
	static readonly StringToken HistoryName = new( "SplitRcHistory" );
	static readonly StringToken AtlasOutName = new( "SplitRcAtlasOut" );
	static readonly StringToken AtlasName = new( "SplitRcAtlas" );
	static readonly StringToken OutName = new( "SplitRcOut" );
	static readonly StringToken IntensityName = new( "SplitRcIntensity" );

	/// <summary>
	/// Mirrors <c>SplitRcConstants_t</c> (sbox/classes/split_rc.slangh).
	/// </summary>
	[StructLayout( LayoutKind.Sequential )]
	struct Constants
	{
		public Vector4 Grid;
		public Vector4 Camera;
		public Vector4 Jitter;
		public Vector4 Sun;
		public Vector4 SunColor;
		public Vector4 Ambient;
		public int Frame, MaxAge, RayStep, Cascade;
		public int Width, Height, RaysX, RaysY;
		public int HistoryRays, DepositLimit, Debug, HasHistory;
		public int Pool0, Pool1, Pool2, Pool3;
		public int RayX, RayY, Pad0, Pad1;
	}

	Constants constants;

	// Every cascade's part of each buffer follows the one before it (SplitRcMath)
	GpuBuffer hash, probes, free, accum, merged;
	readonly int[] pools = new int[SplitRcMath.Cascades];
	int quality = -1;

	// Cascade 0's irradiance, a tile a probe; the viewport's resolved light; and the last frame as lit
	GpuTexture atlas, output, history;

	GlobalIlluminationSettings settings;
	TraceBackend traceBackend;
	float spacing, lodDistance;

	// The probes hold nothing yet, or what they hold is for another grid or trace backend
	bool reset;

	// Frames lit, from 1: a probe's record names the last that used it. And the frame the history is of, 0 for none
	uint frameIndex;
	uint historyFrame;

	bool lighting, warned;

	/// <summary>
	/// Make the shader on the main thread, before anything records with it.
	/// </summary>
	public static void WarmUp() => _ = Compute;

	/// <summary>The viewport's light this frame, or null while the frame has none.</summary>
	internal GpuTexture Output => lighting ? output : null;

	/// <summary>The probes in each cascade's pool, for the tests.</summary>
	internal ReadOnlySpan<int> Pools => pools;

	/// <summary>
	/// Whether a frame is one the cascades light: a perspective camera's own view with a depth prepass, whose colour is linear.
	/// Not a reflection, a capture or the 3D skybox, and not a child view that draws without its camera's stages.
	/// </summary>
	internal static bool Lights( RenderFrame frame )
	{
		var view = frame.View;
		if ( !frame.Settings.GlobalIllumination.Enabled || frame.IsSkybox || !frame.System.DepthPrepass ) return false;
		if ( view.Orthographic || view.Reflection || view.Capture ) return false;
		if ( frame.Stages is null && frame.World.Rendering > 1 ) return false;
		return frame.Output.Target?.Color is { } color && color.Format.IsFloat() && view.Viewport.Width >= 1 && view.Viewport.Height >= 1;
	}

	/// <summary>
	/// Take the frame's settings and make what it needs, on the main thread before setup, which gives shaders the index of
	/// what this returns: the texture the frame's light is resolved into, or null for a frame the cascades don't light.
	/// Turning them off in the settings releases everything; a view they don't light leaves it for the next that they do.
	/// </summary>
	public GpuTexture BeginFrame( RenderFrame frame )
	{
		lighting = false;
		var wanted = frame.Settings.GlobalIllumination;
		if ( !wanted.Enabled )
		{
			Release();
			return null;
		}

		if ( !Lights( frame ) ) return null;

		WarmUp();
		settings = wanted;
		EnsureProbes( Math.Clamp( wanted.Quality, 0, 2 ) );

		var view = frame.View;
		var backend = wanted.RayTracing && view.GlobalIlluminationRayTracingScene is not null ? TraceBackend.RayQuery
			: wanted.OffScreen && view.GlobalIlluminationScene ? TraceBackend.Software
			: TraceBackend.Screen;
		if ( backend != traceBackend )
		{
			traceBackend = backend;
			reset = true;
			historyFrame = 0;
		}

		// Denser probes with the pools that hold them: the probes on screen go with the square of this
		var probeSpacing = Math.Clamp( wanted.ProbeSpacing, 0.25f, 4096.0f );
		var lodEnd = probeSpacing * Math.Min( 16 + 8 * quality, SplitRcMath.MaxLodDistance );
		if ( probeSpacing != spacing || lodEnd != lodDistance )
		{
			spacing = probeSpacing;
			lodDistance = lodEnd;
			reset = true;
		}

		EnsureTargets( frame );
		frameIndex++;
		lighting = true;
		return output;
	}

	void EnsureProbes( int wanted )
	{
		if ( wanted == quality && hash is not null ) return;

		ReleaseProbes();
		quality = wanted;
		SplitRcMath.Pools( quality, pools );

		const GpuBuffer.UsageFlags usage = GpuBuffer.UsageFlags.ByteAddress;
		var count = SplitRcMath.Probes( pools );
		hash = new GpuBuffer( count * 2 * 2, 4, usage, "Borealis split rc hash" );
		probes = new GpuBuffer( count * (SplitRcMath.ProbeBytes / 4), 4, usage, "Borealis split rc probes" );
		free = new GpuBuffer( count + SplitRcMath.Cascades, 4, usage, "Borealis split rc free" );
		accum = new GpuBuffer( SplitRcMath.AccumEntries( pools ) * (SplitRcMath.AccumBytes / 4), 4, usage, "Borealis split rc deposits" );
		merged = new GpuBuffer( SplitRcMath.MergedEntries( pools ) * (SplitRcMath.MergedBytes / 4), 4, usage, "Borealis split rc cones" );

		var device = RenderHost.Current.Device;
		var size = SplitRcMath.AtlasSize( pools[0] );
		atlas = device.CreateTexture( TextureDesc.Target( size.x, size.y, TextureFormat.RGBA16161616F ) with { Storage = true }, "Borealis split rc irradiance" );
		device.Clear( atlas, Color.Transparent );
		reset = true;
	}

	void EnsureTargets( RenderFrame frame )
	{
		var device = RenderHost.Current.Device;
		var viewport = frame.View.Viewport;
		var width = (int)viewport.Width;
		var height = (int)viewport.Height;
		if ( output is null || output.Width != width || output.Height != height )
		{
			output?.Dispose();
			output = device.CreateTexture( TextureDesc.Target( width, height, TextureFormat.RGBA16161616F ) with { Storage = true }, "Borealis split rc light" );
			device.Clear( output, Color.Transparent );
		}

		// The whole target, as the view's last frame left it: single-sampled, which a multisampled colour resolves into
		var color = frame.Output.Target.Color;
		if ( history is null || history.Width != color.Width || history.Height != color.Height || history.Format != color.Format )
		{
			history?.Dispose();
			history = device.CreateTexture( TextureDesc.Target( color.Width, color.Height, color.Format ), "Borealis split rc lit history" );
			device.Clear( history, Color.Transparent );
			historyFrame = 0;
		}
	}

	/// <summary>
	/// Place this frame's probes, trace and split its rays, merge the cascades and resolve the viewport's light, from the
	/// frame's depth chain (<c>DepthChainDownsample</c>) and, where it has them, its triangle normals
	/// (<c>BorealisIdsNormals</c>). The result is readable by the frame's draws after.
	/// </summary>
	public void Render( GpuContext rc, RenderFrame frame )
	{
		if ( !lighting ) return;

		rc.Invalidate();

		var view = frame.View;
		var width = output.Width;
		var height = output.Height;
		var step = Math.Clamp( settings.Resolution, 1, 4 );
		var raysX = (width + step - 1) / step;
		var raysY = (height + step - 1) / step;

		// Each frame a different pixel of every block, and the whole sequence of directions somewhere else on the square
		// (algorithm 3's jitter)
		var block = (int)((frameIndex * 7u) % (uint)(step * step));

		// What a ray traced through the scene's geometry finds its hit lit by: the world's sun and ambient light
		var world = frame.World.Lighting;
		var ambient = view.AmbientLight ?? world.AmbientColor;
		constants = new Constants
		{
			Grid = new Vector4( spacing, lodDistance, RayLength, LodOverlap ),
			Camera = new Vector4( view.Position, settings.NearField ? 1.0f : 0.0f ),
			Jitter = new Vector4( Scramble( frameIndex ), Scramble( frameIndex ^ 0x9e3779b9u ), 0, 0 ),
			Sun = new Vector4( -world.SunDirection.Normal, SceneReach ),
			SunColor = new Vector4( world.SunColor.r, world.SunColor.g, world.SunColor.b, 0 ),
			Ambient = new Vector4( ambient.r, ambient.g, ambient.b, 0 ),
			Frame = (int)frameIndex,
			MaxAge = MaxAge,
			RayStep = step,
			Width = width,
			Height = height,
			RaysX = raysX,
			RaysY = raysY,
			HistoryRays = HistoryRays,
			DepositLimit = DepositLimit,
			Debug = (int)settings.Debug,
			HasHistory = historyFrame != 0 && historyFrame + 1 == frameIndex ? 1 : 0,
			Pool0 = pools[0],
			Pool1 = pools[1],
			Pool2 = pools[2],
			Pool3 = pools[3],
			RayX = block % step,
			RayY = block / step,
		};

		var material = Compute;
		using var lease = ParameterPool.Borrow( out var parameters );
		parameters.Set( HashName, hash );
		parameters.Set( ProbesName, probes );
		parameters.Set( FreeName, free );
		parameters.Set( AccumName, accum );
		parameters.Set( MergedName, merged );
		parameters.Set( HistoryName, history );
		parameters.Set( AtlasOutName, atlas );
		parameters.Set( AtlasName, atlas );
		parameters.Set( OutName, output );

		const int top = SplitRcMath.Cascades - 1;
		var ok = true;

		var scope = rc.BeginGpuScope( "Split RC Probes" );
		if ( reset )
		{
			for ( int cascade = 0; cascade <= top; cascade++ ) ok &= Linear( rc, material, parameters, Pass.Reset, cascade, pools[cascade] );
		}

		// The hashmaps, made again from the probes that are kept (algorithm 1)
		ok &= Linear( rc, material, parameters, Pass.ClearHash, 0, SplitRcMath.Probes( pools ) * 2 );
		for ( int cascade = 0; cascade <= top; cascade++ ) ok &= Linear( rc, material, parameters, Pass.Maintain, cascade, pools[cascade] );

		// A cascade 0 probe for every ray's surface, then up: each probe's nearest in the cascade above, and its rays
		// counted for it (algorithm 3)
		ok &= Grid( rc, material, parameters, Pass.InsertPixels, raysX, raysY );
		ok &= Linear( rc, material, parameters, Pass.Allocate, 0, SplitRcMath.HashSlots( pools, 0 ) );
		ok &= Grid( rc, material, parameters, Pass.CountPixels, raysX, raysY );
		for ( int cascade = 0; cascade < top; cascade++ )
		{
			ok &= Linear( rc, material, parameters, Pass.InsertUp, cascade, pools[cascade] );
			ok &= Linear( rc, material, parameters, Pass.Allocate, cascade + 1, SplitRcMath.HashSlots( pools, cascade + 1 ) );
			ok &= Linear( rc, material, parameters, Pass.CountUp, cascade, pools[cascade] );
		}

		// Where each probe's rays start in the sequence of directions, from the last cascade down
		ok &= Linear( rc, material, parameters, Pass.OffsetsTop, top, 1 );
		for ( int cascade = top; cascade >= 1; cascade-- ) ok &= Linear( rc, material, parameters, Pass.OffsetsDown, cascade, pools[cascade] );
		rc.EndGpuScope( scope );

		// The trace backend needs this scene only for the ray-query variant.
		scope = rc.BeginGpuScope( "Split RC Trace" );
		parameters.SetCombo( TraceBackendCombo, (int)traceBackend );
		if ( traceBackend == TraceBackend.RayQuery )
			parameters.SetRayTracingScene( view.GlobalIlluminationRayTracingScene );
		var traced = Grid( rc, material, parameters, Pass.Trace, raysX, raysY );
		parameters.SetCombo( TraceBackendCombo, (int)TraceBackend.Screen );
		if ( !traced && traceBackend != TraceBackend.Screen )
			traced = Grid( rc, material, parameters, Pass.Trace, raysX, raysY );
		ok &= traced;
		rc.EndGpuScope( scope );

		scope = rc.BeginGpuScope( "Split RC Merge" );
		for ( int cascade = top; cascade >= 0; cascade-- ) ok &= Linear( rc, material, parameters, Pass.Merge, cascade, pools[cascade] * SplitRcMath.MergedDirections( cascade ) );
		ok &= Linear( rc, material, parameters, Pass.Irradiance, 0, pools[0] * SplitRcMath.AtlasTile * SplitRcMath.AtlasTile );
		rc.EndGpuScope( scope );

		scope = rc.BeginGpuScope( "Split RC Resolve" );
		var intensity = settings.Intensity;
		parameters.Set( IntensityName, float.IsFinite( intensity ) ? MathF.Max( intensity, 0.0f ) : 1.0f );
		ok &= Grid( rc, material, parameters, Pass.Resolve, width, height );
		rc.EndGpuScope( scope );

		if ( ok )
		{
			reset = false;
		}
		else
		{
			// No light rather than part of it: the frame's surfaces keep their ambient light
			rc.ClearTexture( output, Color.Transparent );
			if ( !warned ) RenderHost.Current.Device.Warn( "Borealis: Split Radiance Cascades can't dispatch split_rc_cs; global illumination is off." );
			warned = true;
		}

		// The frame's draws sample it
		rc.BarrierComputeToPixelShaderRead( output );
	}

	/// <summary>A pass over <paramref name="count"/> probes, slots or directions of a cascade.</summary>
	bool Linear( GpuContext rc, GpuMaterial material, ShaderParameters parameters, Pass pass, int cascade, int count )
	{
		constants.Cascade = cascade;
		parameters.SetCombo( PassCombo, (int)pass );
		parameters.SetData( ConstantsName, constants );
		var recorded = rc.TryDispatch( material, parameters, Math.Min( count, LinearWidth ), (count + LinearWidth - 1) / LinearWidth, 1 );
		Order( rc );
		return recorded;
	}

	/// <summary>A pass over the rays, or the viewport's pixels.</summary>
	bool Grid( GpuContext rc, GpuMaterial material, ShaderParameters parameters, Pass pass, int width, int height )
	{
		constants.Cascade = 0;
		parameters.SetCombo( PassCombo, (int)pass );
		parameters.SetData( ConstantsName, constants );
		var recorded = rc.TryDispatch( material, parameters, width, height, 1 );
		Order( rc );
		return recorded;
	}

	/// <summary>Each pass reads what the one before it wrote, in every buffer.</summary>
	void Order( GpuContext rc )
	{
		const GpuAccess access = GpuAccess.ShaderRead | GpuAccess.ShaderWrite;
		rc.BufferBarrier( probes, GpuStage.ComputeShader, access, GpuStage.ComputeShader, access );
	}

	/// <summary>
	/// Keep the frame as lit so far, sky included, for the next frame's rays to read radiance from: the light that bounces
	/// is last frame's, and a bounce of it more each frame.
	/// </summary>
	public void CaptureHistory( GpuContext rc, RenderFrame frame )
	{
		if ( !lighting || frame.Output.Target?.Color is not { } color ) return;
		if ( color.Width != history.Width || color.Height != history.Height || color.Format != history.Format ) return;

		rc.CopyTexture( color, history, 1 );
		rc.BarrierToPixelShaderRead( history );
		historyFrame = frameIndex;
	}

	/// <summary>A frame's offset on one axis, in 0 to 1.</summary>
	static float Scramble( uint n )
	{
		n ^= n >> 16;
		n *= 0x7feb352du;
		n ^= n >> 15;
		n *= 0x846ca68bu;
		n ^= n >> 16;
		return (n >> 8) * (1.0f / 16777216.0f);
	}

	void ReleaseProbes()
	{
		hash?.Dispose();
		probes?.Dispose();
		free?.Dispose();
		accum?.Dispose();
		merged?.Dispose();
		atlas?.Dispose();
		hash = probes = free = accum = merged = null;
		atlas = null;
	}

	void Release()
	{
		ReleaseProbes();
		output?.Dispose();
		history?.Dispose();
		output = history = null;
		quality = -1;
		spacing = lodDistance = 0;
		historyFrame = 0;
		lighting = false;
	}

	/// <summary>Release the probes and targets.</summary>
	public void Dispose() => Release();
}
