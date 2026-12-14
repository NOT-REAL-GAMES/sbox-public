using Borealis.Backend.Upscalers;
using GpuViewConstants = Borealis.Gpu.ViewConstants;

namespace Sandbox;

/// <summary>
/// Upscales scene colour and depth to display resolution before post processing. FSR3 and DLSS use jitter and motion
/// vectors. KRU is KRU 27's spatial upscaler. Without an upscaler, <c>r_supersample</c> over one draws the scene larger than
/// the display and brings it down through TENT's 2x2 tent. With KRU it makes KRU upscale past the display, and TENT brings
/// KRU's output down.
/// </summary>
internal sealed class BorealisVulkanUpscaler : IDisposable
{
	/// <summary>Native's <c>EUpscalerMode</c>.</summary>
	internal enum Mode { Off = 0, Stretch = 1, Fsr1 = 2, Fsr3 = 3, Dlss = 4, Kru = 5, Tent = 6 }

	/// <summary>
	/// The scene drawn this many times the display's size each way and resolved down through TENT's tent, when no upscaler
	/// is selected. One draws at the display size; TENT covers up to three.
	/// </summary>
	[ConVar( "r_supersample", Saved = true, Min = 1, Max = 3, Help = "Supersample the scene by this much each way and resolve it with TENT's tent filter (1 = off, 1-3). Without an upscaler, or after KRU (r_upscaling 5): KRU then upscales to this much over the display and TENT brings it down." )]
	internal static float Supersample { get; set; } = 1.0f;

	/// <summary>
	/// The editor upscales its game views (the Game tab, play mode) as the player's settings ask. The scene view (a tools
	/// camera) always draws at native resolution.
	/// </summary>
	[ConVar( "r_upscaling_editor", Saved = true, Help = "In the editor, upscale game views (Game tab, play mode) as r_upscaling and r_supersample ask. The scene view stays native. 0 = native everywhere in the editor." )]
	internal static bool InEditor { get; set; } = true;

	/// <summary>Whether a camera's main view upscales as the player's settings ask: never a tools camera's.</summary>
	internal static bool Upscales( bool toolsView ) => !toolsView && (!Application.IsEditor || InEditor);

	/// <summary>KRU keeps a history: the last frame's output, reprojected and brought into line with this frame.</summary>
	[ConVar( "r_kru_temporal", Saved = true, Help = "KRU (r_upscaling 5) blends in the last frame's output, reprojected by motion and depth (KRU 27's temporal path). 0 = spatial only." )]
	internal static bool KruTemporalEnabled { get; set; } = true;

	/// <summary>
	/// KRU's history gathers sub-pixel samples: the camera is jittered each frame, as a temporal upscaler's is, and each
	/// display pixel takes most from the frames whose samples fell nearest it. An extension of KRU 27, whose grid is fixed.
	/// </summary>
	[ConVar( "r_kru_jitter", Saved = true, Help = "Jitter the camera under KRU's history so it gathers sub-pixel samples over frames (needs r_kru_temporal). 0 = KRU 27's fixed grid." )]
	internal static bool KruJitterEnabled { get; set; } = true;

	[ConVar( "r_kru_debug", Help = "Show KRU's history use instead of the picture: red = how much history a pixel took, green = history exact enough to go unclamped (fixed grid) or how near this frame's sample fell (jittered), blue = depth agreed with the last frame." )]
	internal static bool KruDebugView { get; set; }

	static readonly StringToken FsrInput = "FsrInput";
	static readonly StringToken FsrOutput = "FsrOutput";
	static readonly StringToken FsrInputViewportSize = "FsrInputViewportSize";
	static readonly StringToken FsrInputSize = "FsrInputSize";
	static readonly StringToken FsrOutputSize = "FsrOutputSize";
	static readonly StringToken FsrRcasAttenuation = "FsrRcasAttenuation";
	static readonly StringToken SourceDepth = "SourceDepth";
	static readonly StringToken KruSource = "KruSource";
	static readonly StringToken KruImage = "KruImage";
	static readonly StringToken KruLevels = "KruLevels";
	static readonly StringToken KruError = "KruError";
	static readonly StringToken KruOutput = "KruOutput";
	static readonly StringToken KruInputSize = "KruInputSize";
	static readonly StringToken KruOutputSize = "KruOutputSize";
	static readonly StringToken KruExposure = "KruExposure";
	static readonly StringToken KruPass = "D_KRU_PASS";
	static readonly StringToken KruMotion = "KruMotion";
	static readonly StringToken KruOldMotion = "KruOldMotion";
	static readonly StringToken KruHistory = "KruHistory";
	static readonly StringToken KruNextHistory = "KruNextHistory";
	static readonly StringToken KruWarp = "KruWarp";
	static readonly StringToken KruRes = "KruRes";
	static readonly StringToken KruTrust = "KruTrust";
	static readonly StringToken KruDebug = "KruDebug";
	static readonly StringToken KruJitter = "KruJitter";
	static readonly StringToken KruOldJitter = "KruOldJitter";
	static readonly StringToken KruJittered = "KruJittered";
	static readonly StringToken TentSource = "TentSource";
	static readonly StringToken TentOutput = "TentOutput";
	static readonly StringToken TentInputSize = "TentInputSize";
	static readonly StringToken TentOutputSize = "TentOutputSize";

	// FSR1 works in 16x16 tiles, 64 threads each
	const int Fsr1TileSize = 16;

	/// <summary>
	/// Chooses the upscaling mode and render scale from the player settings. A sub-native scale without an upscaler uses a
	/// bilinear stretch.
	/// </summary>
	internal static (Mode Mode, float Scale) Settings()
	{
		// Read again only when a convar changed, here or in native: the convars come from native as new strings each time
		var changes = ConVarSystem.Changes;
		if ( settingsRead && settingsChanges == changes ) return settings;
		(settingsRead, settingsChanges) = (true, changes);
		return settings = ReadSettings();
	}

	static bool settingsRead;
	static int settingsChanges;
	static (Mode Mode, float Scale) settings;
	static float settingsSharpness;

	static (Mode Mode, float Scale) ReadSettings()
	{
		// r_upscaling selects up to KRU; TENT follows from r_supersample, alone or after KRU
		var mode = (Mode)Math.Clamp( ConVarSystem.GetInt( "r_upscaling", 0, true ), 0, (int)Mode.Kru );
		if ( mode == Mode.Stretch ) mode = Mode.Off;

		var scale = mode switch
		{
			Mode.Fsr3 => QualityScale( ConVarSystem.GetInt( "r_fsr3_quality", 1, true ) ),
			Mode.Dlss => QualityScale( ConVarSystem.GetInt( "r_dlss_quality", 1, true ) ),
			_ => Math.Clamp( ConVarSystem.GetFloat( "r_render_scale", 1.0f, true ), 0.4f, 1.0f ),
		};

		settingsSharpness = mode switch
		{
			Mode.Fsr1 => Math.Clamp( ConVarSystem.GetFloat( "r_fsr_rcas_sharpness", 0.25f, true ), 0.0f, 1.0f ),
			Mode.Fsr3 => Math.Clamp( ConVarSystem.GetFloat( "r_fsr3_sharpness", 0.5f, true ), 0.0f, 1.0f ),
			_ => 0,
		};

		if ( mode == Mode.Off && Math.Clamp( Supersample, 1.0f, 3.0f ) is var supersample && supersample > 1.0f )
			return (Mode.Tent, supersample);

		if ( mode == Mode.Off && scale < 1.0f ) mode = Mode.Stretch;
		return (mode, scale);
	}

	/// <summary>Below native resolution, temporal upscalers sample one mip finer than the display-size mip.</summary>
	internal static float MipBias( float scale ) => scale >= 1.0f || scale <= 0.0f ? 0.0f : MathF.Log2( scale ) - 1.0f;

	/// <summary>A quality preset's render scale, shared by FSR3 and DLSS (native's <c>QualityPresetToScale</c>).</summary>
	internal static float QualityScale( int quality ) => quality switch
	{
		0 => 1.0f / 3.0f,
		1 => 1.0f / 2.0f,
		2 => 1.0f / 1.7f,
		3 => 1.0f / 1.5f,
		4 => 1.0f,
		_ => 1.0f / 2.0f,
	};

	readonly BorealisVulkanRenderBackend backend;

	public BorealisVulkanUpscaler( BorealisVulkanRenderBackend backend ) => this.backend = backend;

	/// <summary>The mode this frame upscales with; <see cref="Mode.Off"/> renders at the display size.</summary>
	public Mode Active { get; private set; }

	/// <summary>The size the scene renders at this frame.</summary>
	public Vector2Int RenderSize { get; private set; }

	/// <summary>The size it's upscaled to.</summary>
	public Vector2Int DisplaySize { get; private set; }

	/// <summary>
	/// The size KRU upscales to: the display's, or r_supersample times it when TENT follows KRU and brings its output down
	/// to the display (<see cref="KruTent"/>).
	/// </summary>
	public Vector2Int KruSize { get; private set; }

	/// <summary>Whether TENT resolves KRU's supersampled output to the display this frame.</summary>
	public bool KruTent => Active == Mode.Kru && KruSize != DisplaySize;

	/// <summary>Whether a temporal upscaler (FSR3, DLSS) runs this frame: the frame is jittered.</summary>
	public bool IsTemporal => temporal is not null && Active is Mode.Fsr3 or Mode.Dlss;

	/// <summary>Whether KRU runs with its history this frame: unjittered, but it reads motion vectors.</summary>
	public bool KruTemporal => Active == Mode.Kru && KruTemporalEnabled && kruTemporalAllowed;

	/// <summary>Whether KRU's history runs on a jittered camera this frame.</summary>
	public bool KruJitters => KruTemporal && KruJitterEnabled;

	/// <summary>Whether the frame is drawn with a sub-pixel offset: a temporal upscaler's, or KRU's.</summary>
	public bool Jittered => IsTemporal || KruJitters;

	/// <summary>Whether this frame's upscaler reads motion vectors, objects' own motion included.</summary>
	public bool UsesMotion => IsTemporal || KruTemporal;

	/// <summary>
	/// Whether the scene renders single-sampled: every mode but the stretch, as native turns MSAA off for them. TENT is the
	/// anti-aliasing when it supersamples.
	/// </summary>
	public bool SingleSampled => Active is Mode.Fsr1 or Mode.Fsr3 or Mode.Dlss or Mode.Kru or Mode.Tent;

	/// <summary>This frame's jitter in pixels (temporal modes), and as a clip-space offset for the projection.</summary>
	public Vector2 Jitter { get; private set; }
	public Vector2 ClipJitter => RenderSize.x < 1 ? default : new Vector2( 2.0f * Jitter.x / RenderSize.x, -2.0f * Jitter.y / RenderSize.y );

	TemporalUpscaler temporal;
	CutDetector cuts;

	/// <summary>Forget the last frame: the next one cuts, resetting a temporal upscaler's history, as a new view's first does.</summary>
	internal void ForgetHistory() => cuts = default;
	float sharpness;
	int jitterIndex;
	double lastDispatch = -1;
	bool resetHistory;
	static bool warnedDlss, warnedFsr3;

	// Retry failed upscaler creation only after a size or settings change. Initializing the vendor library can be expensive.
	(TemporalUpscalerKind Kind, Vector2Int Render, Vector2Int Display)? failed;

	Texture output, intermediate, depth, motionVectors, temporalDepth;
	RenderTarget depthTarget, motionTarget, temporalDepthTarget;
	static Material motionMaterial;
	ComputeShader easu, rcas, kru, tent;
	RenderAttributes easuAttributes, rcasAttributes, depthAttributes, tentAttributes;
	RenderAttributes[] kruAttributes;
	Texture kruImage, kruError, kruLevels, kruWarp, kruRes, kruTrust, kruOut;

	// Ping-ponged each KRU frame: this frame's output and motion are the next one's history and last motion
	readonly Texture[] kruHistory = new Texture[2], kruMotion = new Texture[2];
	readonly RenderTarget[] kruMotionTarget = new RenderTarget[2];
	static Material kruMotionMaterial;
	int kruParity;
	bool kruHistoryValid, kruMotionReady, kruTemporalAllowed = true;

	// The jitter each of the two motion textures was drawn with, in render pixels
	readonly Vector2[] kruJitter = new Vector2[2];
	int kruJitterIndex;

	/// <summary>
	/// Selects render size and jitter before scene rendering. Without temporal history, FSR3 and DLSS fall back to FSR1
	/// below native resolution and turn off at native resolution.
	/// </summary>
	public bool Begin( Vector2Int display, bool allowed, bool temporalAllowed = true )
	{
		var (mode, scale) = allowed ? Settings() : (Mode.Off, 1.0f);
		sharpness = allowed ? settingsSharpness : 0;
		if ( !temporalAllowed && mode is Mode.Fsr3 or Mode.Dlss )
		{
			mode = scale < 1.0f ? Mode.Fsr1 : Mode.Off;
			sharpness = mode == Mode.Fsr1 ? 0.25f : 0;
		}

		// With r_supersample over one KRU upscales past the display and TENT brings it down; otherwise KRU at the display
		// size has nothing to do
		var tentAfterKru = mode == Mode.Kru ? Math.Clamp( Supersample, 1.0f, 3.0f ) : 1.0f;
		if ( mode == Mode.Kru && scale >= 1.0f && tentAfterKru <= 1.0f ) mode = Mode.Off;

		// A camera that asks for no anti-aliasing gets KRU's spatial path alone
		kruTemporalAllowed = temporalAllowed;
		DisplaySize = display;
		var render = new Vector2Int( Math.Max( 1, (int)(scale * display.x) ), Math.Max( 1, (int)(scale * display.y) ) );

		if ( mode is Mode.Fsr3 or Mode.Dlss && !EnsureTemporal( mode, render, display ) )
		{
			if ( mode == Mode.Dlss && !warnedDlss )
			{
				warnedDlss = true;
				// An NVIDIA GPU whose DLSS didn't start says why above (Borealis.Vulkan: ...)
				Log.Warning( TemporalUpscaler.Supports( backend.Device, TemporalUpscalerKind.Dlss )
					? "DLSS (r_upscaling 4) couldn't start on this system - falling back to no upscaling."
					: "DLSS (r_upscaling 4) is unavailable on this system (requires an NVIDIA GPU) - falling back to no upscaling." );
			}
			else if ( mode == Mode.Fsr3 && !warnedFsr3 )
			{
				warnedFsr3 = true;
				Log.Warning( "FSR3 (r_upscaling 3) couldn't start on this system - falling back to no upscaling." );
			}

			mode = Mode.Off;
		}

		if ( mode is not (Mode.Fsr3 or Mode.Dlss) ) DropTemporal();

		Active = mode;
		Jitter = default;
		if ( mode == Mode.Off )
		{
			RenderSize = display;
			ReleaseTargets();
			return false;
		}

		RenderSize = render;
		KruSize = tentAfterKru > 1.0f
			? new Vector2Int( Math.Max( 1, (int)(tentAfterKru * display.x) ), Math.Max( 1, (int)(tentAfterKru * display.y) ) )
			: display;
		if ( temporal is not null )
		{
			// Native's global mip bias, while a temporal upscaler runs: it lapses once none asks
			backend.RequestMipBias( MipBias( scale ) );

			var (x, y) = temporal.Jitter( jitterIndex );
			jitterIndex = (jitterIndex + 1) % temporal.JitterPhaseCount;
			Jitter = new Vector2( x, y );
		}

		if ( KruJitters )
		{
			// A Halton sequence over the pixel, longer the more output pixels a source pixel covers (as FSR's is)
			var outputScale = scale / tentAfterKru;
			var phases = Math.Max( 8, (int)MathF.Ceiling( 8.0f / (outputScale * outputScale) ) );
			kruJitterIndex = kruJitterIndex % phases + 1;
			Jitter = new Vector2( Halton( kruJitterIndex, 2 ) - 0.5f, Halton( kruJitterIndex, 3 ) - 0.5f );

			// Textures at the display's mip: the history resolves what the render size alone would alias
			backend.RequestMipBias( MathF.Log2( scale ) );
		}

		kruJitter[kruParity] = Jitter;

		MakeTargets();
		return true;
	}

	static float Halton( int index, int radix )
	{
		float fraction = 1.0f, result = 0.0f;
		for ( ; index > 0; index /= radix )
		{
			fraction /= radix;
			result += fraction * (index % radix);
		}

		return result;
	}

	/// <summary>Resets temporal history on a camera cut to avoid blending unrelated views.</summary>
	public void Track( Vector3 position, Rotation rotation, object world )
	{
		var cut = cuts.Cut( position, rotation, world, Application.FrameCount );
		if ( cut && UsesMotion ) resetHistory = true;
	}

	/// <summary>
	/// Treats the first render, skipped frames, world changes and abrupt pose changes as cuts.
	/// World and pose checks also apply to repeated renders in the same frame.
	/// </summary>
	internal struct CutDetector
	{
		/// <summary>The most a camera moves in a frame without cutting: 256 inches, about 6.5 metres.</summary>
		public const float TeleportDistance = 256.0f;

		/// <summary>The most a camera turns in a frame without cutting, in degrees.</summary>
		public const float TeleportAngle = 45.0f;

		Vector3 position;
		Rotation rotation;
		object world;
		ulong frame;
		bool seen;

		/// <summary>Whether <paramref name="frame"/>'s pose cuts from the last one seen, which it then becomes.</summary>
		public bool Cut( Vector3 position, Rotation rotation, object world, ulong frame )
		{
			var cut = !seen || frame > this.frame + 1 || !ReferenceEquals( world, this.world )
				|| position.Distance( this.position ) > TeleportDistance || rotation.Distance( this.rotation ) > TeleportAngle;
			(this.position, this.rotation, this.world, this.frame, seen) = (position, rotation, world, frame, true);
			return cut;
		}
	}

	bool EnsureTemporal( Mode mode, Vector2Int render, Vector2Int display )
	{
		var kind = mode == Mode.Dlss ? TemporalUpscalerKind.Dlss : TemporalUpscalerKind.Fsr3;
		if ( temporal is not null && temporal.Kind == kind && temporal.RenderSize == (render.x, render.y) && temporal.DisplaySize == (display.x, display.y) ) return true;

		if ( failed == (kind, render, display) ) return false;

		DropTemporal();
		TemporalUpscaler.Message ??= ( severity, text ) =>
		{
			if ( severity >= 1 ) Log.Warning( $"Borealis.Vulkan: {text}" );
			else Log.Info( $"Borealis.Vulkan: {text}" );
		};

		try
		{
			temporal = TemporalUpscaler.Create( backend.Device, kind, (render.x, render.y), (display.x, display.y) );
		}
		catch ( Exception e )
		{
			// Whatever the library or its loading throws, the frame renders without it
			Log.Warning( $"Borealis.Vulkan: {kind} couldn't be made: {e.Message}" );
			temporal = null;
		}

		failed = temporal is null ? (kind, render, display) : null;
		jitterIndex = 0;
		lastDispatch = -1;
		resetHistory = true;
		return temporal is not null;
	}

	void DropTemporal()
	{
		if ( temporal is null ) return;

		// What it recorded may still be on the GPU: a settings change, so a wait is fine
		backend.WaitIdle();
		temporal.Dispose();
		temporal = null;
	}

	void MakeTargets()
	{
		output = Target( output, DisplaySize, ImageFormat.RGBA16161616F, "Borealis.Vulkan upscaled colour" );
		depth = DepthTarget( depth, DisplaySize, "Borealis.Vulkan upscaled depth" );
		if ( depthTarget is null || depthTarget.ColorTarget != output || depthTarget.DepthTarget != depth )
		{
			depthTarget?.Dispose();
			depthTarget = RenderTarget.From( output, depth );
		}

		depthAttributes ??= RenderAttributes.CreateManaged();

		if ( Active == Mode.Fsr1 )
		{
			intermediate = Target( intermediate, DisplaySize, ImageFormat.RGBA16161616F, "Borealis.Vulkan FSR1 EASU" );
			easu ??= new ComputeShader( "shaders/passes/frame/fsr1_easu.shader" );
			rcas ??= new ComputeShader( "shaders/passes/frame/fsr1_rcas.shader" );
			easuAttributes ??= RenderAttributes.CreateManaged();
			rcasAttributes ??= RenderAttributes.CreateManaged();
		}

		if ( Active == Mode.Kru )
		{
			kruImage = Target( kruImage, KruSize, ImageFormat.RGBA16161616F, "Borealis.Vulkan KRU image" );
			kruError = Target( kruError, RenderSize, ImageFormat.RGBA16161616F, "Borealis.Vulkan KRU error" );
			kruLevels = Target( kruLevels, RenderSize, ImageFormat.RGBA16161616F, "Borealis.Vulkan KRU levels" );
			kruRes = Target( kruRes, RenderSize, ImageFormat.RGBA16161616F, "Borealis.Vulkan KRU residual" );
			kruTrust = Target( kruTrust, RenderSize, ImageFormat.RGBA16161616F, "Borealis.Vulkan KRU trust" );
			kruWarp = Target( kruWarp, KruSize, ImageFormat.RGBA16161616F, "Borealis.Vulkan KRU warp" );

			// KRU's own output when TENT follows it, at the supersampled size
			if ( KruTent ) kruOut = Target( kruOut, KruSize, ImageFormat.RGBA16161616F, "Borealis.Vulkan KRU supersampled" );
			else
			{
				kruOut?.Dispose();
				kruOut = null;
			}
			for ( var i = 0; i < 2; i++ )
			{
				// A history or motion made again holds nothing of the last frame
				var history = Target( kruHistory[i], KruSize, ImageFormat.RGBA16161616F, "Borealis.Vulkan KRU history" );
				var motion = Target( kruMotion[i], RenderSize, ImageFormat.RGBA16161616F, "Borealis.Vulkan KRU motion" );
				if ( history != kruHistory[i] || motion != kruMotion[i] ) kruHistoryValid = false;
				(kruHistory[i], kruMotion[i]) = (history, motion);
				if ( kruMotionTarget[i] is null || kruMotionTarget[i].ColorTarget != motion )
				{
					kruMotionTarget[i]?.Dispose();
					kruMotionTarget[i] = RenderTarget.From( motion );
				}
			}
			if ( KruTemporal ) kruMotionMaterial ??= Material.FromShader( "shaders/passes/frame/kru_motion.shader" );
			kru ??= new ComputeShader( "shaders/passes/frame/kru_spatial_cs.shader" );
			if ( kruAttributes is null )
			{
				kruAttributes = new RenderAttributes[KruPasses];
				for ( var i = 0; i < KruPasses; i++ ) kruAttributes[i] = RenderAttributes.CreateManaged();
			}
		}

		if ( Active == Mode.Tent || KruTent )
		{
			tent ??= new ComputeShader( "shaders/passes/frame/tent_resolve_cs.shader" );
			tentAttributes ??= RenderAttributes.CreateManaged();
		}

		if ( temporal is not null )
		{
			motionVectors = Target( motionVectors, RenderSize, ImageFormat.RGBA16161616F, "Borealis.Vulkan motion vectors" );

			// The upscalers read depth alone (FidelityFX views it as D32), where the frame's has stencil
			if ( temporalDepth is null || temporalDepth.Width != RenderSize.x || temporalDepth.Height != RenderSize.y )
			{
				temporalDepth?.Dispose();
				temporalDepth = Texture.CreateRenderTarget().WithSize( RenderSize.x, RenderSize.y ).WithFormat( ImageFormat.D32 ).Create( "Borealis.Vulkan upscaler depth" );
			}

			if ( temporalDepthTarget is null || temporalDepthTarget.ColorTarget != motionVectors || temporalDepthTarget.DepthTarget != temporalDepth )
			{
				temporalDepthTarget?.Dispose();
				temporalDepthTarget = RenderTarget.From( motionVectors, temporalDepth );
			}

			if ( motionTarget is null || motionTarget.ColorTarget != motionVectors )
			{
				motionTarget?.Dispose();
				motionTarget = RenderTarget.From( motionVectors );
			}

			motionMaterial ??= Material.FromShader( "shaders/passes/frame/motion_vectors.shader" );
		}
	}

	static Texture Target( Texture existing, Vector2Int size, ImageFormat format, string name )
	{
		if ( existing is not null && existing.Width == size.x && existing.Height == size.y ) return existing;
		existing?.Dispose();
		return Texture.CreateRenderTarget().WithSize( size.x, size.y ).WithFormat( format ).WithUAVBinding().Create( name );
	}

	static Texture DepthTarget( Texture existing, Vector2Int size, string name )
	{
		if ( existing is not null && existing.Width == size.x && existing.Height == size.y ) return existing;
		existing?.Dispose();
		return Texture.CreateRenderTarget().WithSize( size.x, size.y ).WithDepthFormat().Create( name );
	}

	/// <summary>
	/// Upscales into display-size colour and depth after the viewmodel and switches subsequent stages to the unjittered
	/// viewport.
	/// Temporal upscalers take the vertical field of view in radians.
	/// </summary>
	public void Upscale( BorealisVulkanFrame frame, BorealisVulkanView view, Rect displayViewport, in GpuViewConstants upscaledConstants, float zNear, float verticalFov )
	{
		var renderViewport = view.Viewport;
		var color = frame.SceneColor;
		var sceneDepth = frame.SceneDepth;
		if ( color is null || output is null ) return;

		// The temporal inputs at the render size: camera motion from depth (through the frame's depth chain and last frame's
		// projection), drawn with the scene's constants
		var temporalReady = false;
		if ( temporal is not null && sceneDepth is not null && motionTarget is not null )
		{
			// The depth copied first, into the motion vectors' target (the resolve writes depth alone)
			Graphics.RenderTarget = temporalDepthTarget;
			Graphics.Viewport = renderViewport;
			Graphics.Clear( Color.Transparent, false, true, true );
			depthAttributes.Set( SourceDepth, sceneDepth );
			depthAttributes.SetCombo( "D_MSAA", false );
			depthAttributes.SetCombo( "D_UPSCALE", false );
			Graphics.Blit( DepthResolve, depthAttributes );

			Graphics.RenderTarget = motionTarget;
			Graphics.Viewport = renderViewport;
			Graphics.Clear( Color.Transparent, true, false, false );
			Graphics.Blit( motionMaterial );
			temporalReady = true;
		}

		// The depth first, into the output's target (the resolve writes depth alone), before the colour fills the output
		if ( sceneDepth is not null )
		{
			Graphics.RenderTarget = depthTarget;
			Graphics.Viewport = displayViewport;
			Graphics.Clear( Color.Transparent, false, true, true );
			depthAttributes.Set( SourceDepth, sceneDepth );
			depthAttributes.SetCombo( "D_MSAA", frame.Multisampled );
			depthAttributes.SetCombo( "D_UPSCALE", true );
			depthAttributes.Set( "OutputToSourceScale", new Vector2( (float)RenderSize.x / DisplaySize.x, (float)RenderSize.y / DisplaySize.y ) );
			Graphics.Blit( DepthResolve, depthAttributes );
		}

		// KRU's motion to the last frame, with view depth, at the render size
		kruMotionReady = false;
		if ( KruTemporal && sceneDepth is not null && kruMotionMaterial is not null )
		{
			Graphics.RenderTarget = kruMotionTarget[kruParity];
			Graphics.Viewport = renderViewport;
			Graphics.Clear( Color.Transparent, true, false, false );
			Graphics.Blit( kruMotionMaterial );
			kruMotionReady = true;
		}

		Graphics.RenderTarget = null;
		switch ( Active )
		{
			case Mode.Fsr1:
				Fsr1( color, renderViewport, displayViewport );
				break;

			case Mode.Kru when KruTent:
				Kru( color, renderViewport, KruSize, kruOut, upscaledConstants.ToneMapScalarLinear );
				Tent( kruOut, new Rect( 0, 0, KruSize.x, KruSize.y ), displayViewport );
				break;

			case Mode.Kru:
				Kru( color, renderViewport, new Vector2Int( (int)displayViewport.Width, (int)displayViewport.Height ), output, upscaledConstants.ToneMapScalarLinear );
				break;

			case Mode.Tent:
				Tent( color, renderViewport, displayViewport );
				break;

			case Mode.Fsr3:
			case Mode.Dlss:
				if ( !temporalReady || !Temporal( color, zNear, verticalFov ) ) backend.StretchBlit( color, renderViewport, output, displayViewport );
				break;

			default:
				backend.StretchBlit( color, renderViewport, output, displayViewport );
				break;
		}

		view.Viewport = displayViewport;
		frame.Upscaled( output, depth, upscaledConstants, view );
	}

	static Material depthResolve;
	static Material DepthResolve => depthResolve ??= Material.FromShader( "shaders/passes/frame/depthresolve.shader" );

	/// <summary>Make the materials upscaling draws with, on the main thread at startup: frames draw on the render thread.</summary>
	internal static void WarmUp()
	{
		_ = DepthResolve;
		motionMaterial ??= Material.FromShader( "shaders/passes/frame/motion_vectors.shader" );
		kruMotionMaterial ??= Material.FromShader( "shaders/passes/frame/kru_motion.shader" );
	}

	/// <summary>Made outside any block, with the rest of a frame's materials (materials can't be made while drawing).</summary>
	public static void Prepare() => _ = DepthResolve;

	void Fsr1( Texture color, Rect renderViewport, Rect displayViewport )
	{
		var lowSize = new Vector2( renderViewport.Width, renderViewport.Height );
		var fullSize = new Vector2( displayViewport.Width, displayViewport.Height );
		var groups = new Vector2Int( ((int)fullSize.x + Fsr1TileSize - 1) / Fsr1TileSize, ((int)fullSize.y + Fsr1TileSize - 1) / Fsr1TileSize );
		if ( groups.x <= 0 || groups.y <= 0 ) return;

		easuAttributes.Set( FsrInput, color );
		easuAttributes.Set( FsrOutput, intermediate );
		easuAttributes.Set( FsrInputViewportSize, lowSize );
		easuAttributes.Set( FsrInputSize, lowSize );
		easuAttributes.Set( FsrOutputSize, fullSize );
		easu.DispatchWithAttributes( easuAttributes, groups.x * 64, groups.y, 1 );

		rcasAttributes.Set( FsrInput, intermediate );
		rcasAttributes.Set( FsrOutput, output );
		rcasAttributes.Set( FsrInputViewportSize, fullSize );
		rcasAttributes.Set( FsrInputSize, fullSize );
		rcasAttributes.Set( FsrOutputSize, fullSize );
		rcasAttributes.Set( FsrRcasAttenuation, (1.0f - sharpness) * 2.0f );
		rcas.DispatchWithAttributes( rcasAttributes, groups.x * 64, groups.y, 1 );
	}

	// KRU's passes, as kru_spatial_cs's D_KRU_PASS numbers them
	const int KruPlane = 0, KruDiffuse = 1, KruResidual = 2, KruCorrect = 3, KruLift = 4, KruLevel = 5,
		KruWarpPass = 6, KruErrors = 7, KruConfidence = 8, KruResolve = 9;

	// The most dispatches a frame, each with its own attributes: a pass's textures differ from the last time it ran
	const int KruPasses = 10;

	/// <summary>
	/// KRU 27's upscaler (kru_spatial_cs): its live spatial path, a limited plane, a diffusion and two corrections that put
	/// back what each source pixel lost over its exact area; and with history, its fixed-grid temporal path, the last output
	/// reprojected, brought into line with this frame's source and blended in as far as the two agree. It upscales into
	/// <paramref name="target"/>, <paramref name="full"/> in size: the output, or TENT's source when TENT follows.
	/// </summary>
	void Kru( Texture color, Rect renderViewport, Vector2Int full, Texture target, float exposure )
	{
		var lowSize = new Vector2( renderViewport.Width, renderViewport.Height );
		var fullSize = new Vector2( full.x, full.y );
		if ( lowSize.x < 1 || lowSize.y < 1 || full.x < 1 || full.y < 1 || target is null ) return;

		var low = new Vector2Int( (int)lowSize.x, (int)lowSize.y );
		var current = kruParity;
		var last = 1 - current;
		var history = kruMotionReady && kruHistoryValid && !resetHistory;
		var jittered = KruJitters;
		var index = 0;

		// Every texture slot bound: what the pass reads, else a texture it doesn't write
		void Pass( int pass, Texture into, Vector2Int size, Texture image = null, Texture error = null )
		{
			var a = kruAttributes[index++];
			var next = kruHistory[current];
			var spare = into != kruLevels ? kruLevels : kruTrust;
			Texture Read( Texture t ) => t is null || t == into || t == next ? spare : t;

			a.SetCombo( KruPass, pass );
			a.Set( KruSource, color );
			a.Set( KruLevels, Read( kruLevels ) );
			a.Set( KruImage, Read( image ) );
			a.Set( KruError, Read( error ) );
			a.Set( KruMotion, Read( kruMotion[current] ) );
			a.Set( KruOldMotion, Read( kruMotion[last] ) );
			a.Set( KruHistory, Read( kruHistory[last] ) );
			a.Set( KruWarp, Read( kruWarp ) );
			a.Set( KruRes, Read( kruRes ) );
			a.Set( KruTrust, Read( kruTrust ) );
			a.Set( KruOutput, into );
			a.Set( KruNextHistory, next );
			a.Set( KruInputSize, lowSize );
			a.Set( KruOutputSize, fullSize );
			a.Set( KruExposure, exposure );
			a.Set( KruDebug, KruDebugView ? 1 : 0 );
			a.Set( KruJitter, kruJitter[current] );
			a.Set( KruOldJitter, kruJitter[last] );
			a.Set( KruJittered, jittered ? 1 : 0 );
			kru.DispatchWithAttributes( a, size.x, size.y, 1 );
		}

		Pass( KruLevel, kruLevels, low );
		if ( history )
		{
			Pass( KruWarpPass, kruWarp, full );

			// The fixed grid's test of the history against this frame's source: a jittered sample is meant to differ
			if ( !jittered )
			{
				Pass( KruErrors, kruRes, low );
				Pass( KruConfidence, kruTrust, low );
			}
		}

		// Two output-size images: A is kruImage, and B borrows the target until the last pass writes it from A
		Pass( KruPlane, kruImage, full );
		Pass( KruDiffuse, target, full, image: kruImage );
		Pass( KruResidual, kruError, low, image: target );
		Pass( KruCorrect, kruImage, full, image: target, error: kruError );
		Pass( KruResidual, kruError, low, image: kruImage );
		Pass( history ? KruResolve : KruLift, target, full, image: kruImage, error: kruError );

		// The output is the next frame's history only if it has motion to reproject it with
		kruHistoryValid = kruMotionReady;
		resetHistory = false;
		kruParity = last;
	}

	/// <summary>TENT: the supersampled scene brought down to the display through the 2x2 tent (tent_resolve_cs).</summary>
	void Tent( Texture color, Rect renderViewport, Rect displayViewport )
	{
		var highSize = new Vector2( renderViewport.Width, renderViewport.Height );
		var fullSize = new Vector2( displayViewport.Width, displayViewport.Height );
		if ( highSize.x < 1 || highSize.y < 1 || fullSize.x < 1 || fullSize.y < 1 ) return;

		tentAttributes.Set( TentSource, color );
		tentAttributes.Set( TentOutput, output );
		tentAttributes.Set( TentInputSize, highSize );
		tentAttributes.Set( TentOutputSize, fullSize );
		tent.DispatchWithAttributes( tentAttributes, (int)fullSize.x, (int)fullSize.y, 1 );
	}

	bool Temporal( Texture color, float zNear, float verticalFov )
	{
		// Wall-clock time between dispatches, clamped as native's (a hitch decays the history hard for one frame otherwise)
		var now = RealTime.NowDouble;
		var delta = lastDispatch < 0 ? 16.6f : Math.Clamp( (float)((now - lastDispatch) * 1000.0), 1.0f, 100.0f );
		lastDispatch = now;

		var settings = new TemporalUpscaler.Frame
		{
			JitterX = Jitter.x,
			JitterY = Jitter.y,
			Sharpness = sharpness,
			FrameTimeDeltaMs = delta,
			CameraNear = zNear,
			CameraFovVertical = verticalFov,
			Reset = resetHistory,
		};

		resetHistory = false;
		return backend.UpscaleTemporal( temporal, color, temporalDepth, motionVectors, output, settings );
	}

	public void Dispose()
	{
		DropTemporal();
		ReleaseTargets();
	}

	// Nothing kept while the frame doesn't upscale
	void ReleaseTargets()
	{
		if ( output is null && motionVectors is null ) return;
		depthTarget?.Dispose();
		motionTarget?.Dispose();
		temporalDepthTarget?.Dispose();
		output?.Dispose();
		intermediate?.Dispose();
		kruImage?.Dispose();
		kruError?.Dispose();
		kruLevels?.Dispose();
		kruWarp?.Dispose();
		kruRes?.Dispose();
		kruTrust?.Dispose();
		kruOut?.Dispose();
		for ( var i = 0; i < 2; i++ )
		{
			kruMotionTarget[i]?.Dispose();
			kruHistory[i]?.Dispose();
			kruMotion[i]?.Dispose();
			kruMotionTarget[i] = null;
			kruHistory[i] = kruMotion[i] = null;
		}
		kruHistoryValid = false;
		depth?.Dispose();
		motionVectors?.Dispose();
		temporalDepth?.Dispose();
		depthTarget = motionTarget = temporalDepthTarget = null;
		output = intermediate = kruImage = kruError = kruLevels = kruWarp = kruRes = kruTrust = kruOut = depth = motionVectors = temporalDepth = null;
	}
}
