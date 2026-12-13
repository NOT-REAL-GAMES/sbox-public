namespace Sandbox.Rendering;

/// <summary>
/// Real-time indirect diffuse light by Split Radiance Cascades, as convars. Borealis makes it
/// (<c>Borealis.SplitRadianceCascades</c>); experimental, and off unless turned on.
/// </summary>
internal static class GlobalIlluminationOptions
{
	/// <summary>
	/// Whether cameras light their views with the cascades.
	/// </summary>
	[ConVar( "r.gi.enabled", Help = "Real-time diffuse global illumination (Split Radiance Cascades). Experimental." )]
	public static bool Enabled { get; set; } = false;

	/// <summary>
	/// Multiplier for the resolved diffuse bounce light.
	/// </summary>
	[ConVar( "r.gi.intensity", Min = 0.0f, Help = "Scale the real-time diffuse bounce light. 0 removes the bounce and 1 uses the default brightness." )]
	public static float Intensity { get; set; } = 1.0f;

	/// <summary>
	/// Pixels between rays on each axis.
	/// </summary>
	[ConVar( "r.gi.resolution", Min = 1, Max = 4, Help = "Pixels between global illumination rays on each axis (1: a ray from every pixel each frame, 2: from one in four)." )]
	public static int Resolution { get; set; } = 2;

	/// <summary>
	/// The distance between the finest probes nearest the camera, in world units.
	/// </summary>
	[ConVar( "r.gi.spacing", Min = 1.0f, Max = 256.0f, Help = "Distance between the finest global illumination probes near the camera, in units. It doubles each time the distance to the camera does." )]
	public static float ProbeSpacing { get; set; } = 8.0f;

	/// <summary>
	/// Whether occlusion nearer than a probe spacing is found at every pixel.
	/// </summary>
	[ConVar( "r.gi.nearfield", Help = "Find occlusion finer than the global illumination probes at every pixel, from depth." )]
	public static bool NearField { get; set; } = true;

	/// <summary>
	/// How many probes are kept: each step doubles them and their memory.
	/// </summary>
	[ConVar( "r.gi.quality", Min = 0, Max = 2, Help = "How many global illumination probes are kept (0 to 2). Each step doubles them and the memory they take." )]
	public static int Quality { get; set; } = 1;

	/// <summary>
	/// Whether rays the screen can't answer are traced against the scene's static geometry
	/// (<see cref="Sandbox.GlobalIlluminationSceneSystem"/>).
	/// </summary>
	[ConVar( "r.gi.offscreen", Help = "Trace global illumination rays that leave the screen against the scene's static geometry, lit by the sun and the ambient light. Experimental." )]
	public static bool OffScreen { get; set; } = false;

	/// <summary>
	/// What to show in place of the light.
	/// </summary>
	[ConVar( "r.gi.debug", Min = 0, Max = 3, Help = "Show global illumination state as indirect light (0: off, 1: how much was resolved, 2: probes, 3: levels of detail)." )]
	public static int Debug { get; set; } = 0;
}
