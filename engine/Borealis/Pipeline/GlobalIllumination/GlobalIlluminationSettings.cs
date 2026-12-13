namespace Borealis;

/// <summary>
/// How a view's indirect diffuse light is made by Split Radiance Cascades (<see cref="RenderHost.GlobalIllumination"/>).
/// The default value is off.
/// </summary>
public readonly struct GlobalIlluminationSettings
{
	/// <summary>
	/// Settings with their defaults, off until <see cref="Enabled"/> is set.
	/// </summary>
	public GlobalIlluminationSettings() { }

	/// <summary>
	/// Light views with the cascades.
	/// </summary>
	public bool Enabled { get; init; }

	/// <summary>
	/// Multiplier for resolved diffuse bounce light. Probe coverage is independent of this value.
	/// </summary>
	public float Intensity { get; init; } = 1.0f;

	/// <summary>
	/// Pixels between rays on each axis: 1 traces a ray from every pixel each frame, 2 from a pixel in every four.
	/// </summary>
	public int Resolution { get; init; } = 2;

	/// <summary>
	/// The distance between the finest probes nearest the camera, in world units. Occlusion finer than this is left to
	/// <see cref="NearField"/>.
	/// </summary>
	public float ProbeSpacing { get; init; } = 8;

	/// <summary>
	/// Find occlusion nearer than a probe spacing at every pixel, from depth (the paper's cascade -1).
	/// </summary>
	public bool NearField { get; init; } = true;

	/// <summary>
	/// How many probes are kept, from 0 to 2: each step doubles them, and the memory they take.
	/// </summary>
	public int Quality { get; init; } = 1;

	/// <summary>
	/// Trace rays the screen can't answer against the scene's static geometry, in views that have it
	/// (<see cref="RenderView.GlobalIlluminationScene"/>), lit by the sun and the ambient light.
	/// </summary>
	public bool OffScreen { get; init; }

	/// <summary>
	/// Trace against scene geometry first where the view has a hardware ray tracing scene. Visible hits can use the
	/// previous frame's radiance, while off-screen hits use sun and ambient light.
	/// </summary>
	public bool RayTracing { get; init; } = true;

	/// <summary>
	/// What to show in place of the light.
	/// </summary>
	public GlobalIlluminationDebug Debug { get; init; }
}

/// <summary>
/// Views of Split Radiance Cascades' state, drawn as a surface's indirect light (<see cref="GlobalIlluminationSettings.Debug"/>).
/// </summary>
public enum GlobalIlluminationDebug
{
	/// <summary>The light itself.</summary>
	None,

	/// <summary>How much of each pixel's hemisphere the cascades resolved: the rest falls back to ambient light.</summary>
	Resolved,

	/// <summary>The finest probe nearest each pixel, each a colour; black where there is none.</summary>
	Probes,

	/// <summary>Each pixel's level of detail, and in blue its blend towards the next.</summary>
	Lods,
}
