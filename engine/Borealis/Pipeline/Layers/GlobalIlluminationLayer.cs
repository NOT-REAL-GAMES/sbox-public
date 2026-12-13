namespace Borealis;

/// <summary>
/// Resolves the frame's indirect diffuse light with Split Radiance Cascades (<see cref="SplitRadianceCascades"/>) after the
/// depth chain and the prepass's normals, before anything is shaded: forward shading reads the result at each pixel
/// (<c>GlobalIllumination::Sample</c>, sbox/classes/global_illumination.slangh).
/// </summary>
internal sealed class GlobalIlluminationLayer : RenderLayer
{
	public override bool DrawsIntoFrame( RenderFrame frame ) => false;

	public GlobalIlluminationLayer() : base( "Global Illumination" ) { }

	public override bool IsNeeded( RenderFrame frame ) => frame.GlobalIllumination is not null;

	// split_rc_cs marches the depth chain, and reads the triangle normals and object motion where the frame resolves them
	public override FrameResources Reads( RenderFrame frame ) => FrameResources.DepthChain
		| (IdsNormalsLayer.ReadsOf( frame ) != IdsReads.None ? FrameResources.IdsNormals : FrameResources.None);

	public override FrameResources Writes => FrameResources.GlobalIllumination;

	// What reads it is the frame's shading, by a texture index in its view's attributes, which the planner doesn't see
	public override bool HasSideEffects => true;

	public override void Record( RenderFrame frame, GpuContext rc, ref RenderStats stats )
	{
		using var zone = Zones.GlobalIllumination.Start();
		frame.System.GlobalIllumination.Render( rc, frame );
	}
}

/// <summary>
/// Keeps the frame as lit, once the sky is drawn, for the next frame's rays to read the radiance of what they hit
/// (<see cref="SplitRadianceCascades.CaptureHistory"/>).
/// </summary>
internal sealed class GlobalIlluminationHistoryLayer : RenderLayer
{
	public override bool DrawsIntoFrame( RenderFrame frame ) => false;

	public GlobalIlluminationHistoryLayer() : base( "Global Illumination history" ) { }

	public override bool IsNeeded( RenderFrame frame ) => frame.GlobalIllumination is not null;

	public override void Record( RenderFrame frame, GpuContext rc, ref RenderStats stats )
	{
		using var zone = Zones.GlobalIllumination.Start();
		frame.System.GlobalIllumination.CaptureHistory( rc, frame );
	}
}
