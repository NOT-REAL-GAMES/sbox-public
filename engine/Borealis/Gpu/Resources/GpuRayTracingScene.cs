namespace Borealis;

/// <summary>World-space triangles that a compute shader can intersect using hardware ray queries.</summary>
public abstract class GpuRayTracingScene : IDisposable
{
	internal static readonly StringToken BindingName = new( "RayTracingScene" );

	/// <summary>Release the acceleration structure after its GPU work has finished.</summary>
	public abstract void Dispose();
}
