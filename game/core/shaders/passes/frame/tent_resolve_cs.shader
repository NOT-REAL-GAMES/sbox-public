// tent_resolve_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "TENT supersample resolve";
//
// TENT: the scene drawn larger than the display, brought down to it through a tent. Each display pixel is the scene
// weighed by W(x, y) = (1 - |x|)(1 - |y|) about the pixel's middle, with x and y in display pixels, so the tent is two of
// them wide each way and reaches the middles of the pixels beside it.
//
// Each source pixel is a small square of one colour, and its share of a display pixel is the tent's volume over that
// square, found exactly from the area under one side of the tent. A source pixel's shares in all the display's pixels
// come to one whatever the two sizes are: no light is made or lost, and nothing has to be divided by what they came to.
//
// The scene's colour here is already linear light (before tonemapping), so it is weighed as it is.

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"

float2 g_vTentInputSize		< Attribute( "TentInputSize" ); >;
float2 g_vTentOutputSize	< Attribute( "TentOutputSize" ); >;

Texture2D<float4>	g_tTentSource	< Attribute( "TentSource" ); SrgbRead( false ); >;
RWTexture2D<float4>	g_tTentOutput	< Attribute( "TentOutput" ); >;

// The area under 1 - |u| from nought to x, for x within the tent and held to it
float TentArea( float x )
{
	x = clamp( x, -1.0, 1.0 );
	return x - 0.5 * x * abs( x );
}

// How many source pixels a side the tent reaches at most, for a source up to three times the display's size: six that it
// covers and one more that it covers a part of at each end when they do not line up
#define TENT_MOST 8

// middle is the display pixel's middle and scale how many source pixels go to one display pixel each way, both in source
// pixels; size is the source's
float3 TentResolve( float2 middle, float2 scale, int2 size )
{
	int2 first = int2( floor( middle - scale ) );
	int2 count = min( int2( ceil( middle + scale ) ) - first, int2( TENT_MOST, TENT_MOST ) );
	float across[TENT_MOST];
	[unroll] for ( int i = 0; i < TENT_MOST; ++i )
		across[i] = i < count.x ? TentArea( ( float( first.x + i + 1 ) - middle.x ) / scale.x ) - TentArea( ( float( first.x + i ) - middle.x ) / scale.x ) : 0.0;

	float3 light = 0;
	[loop] for ( int j = 0; j < count.y; ++j )
	{
		float down = TentArea( ( float( first.y + j + 1 ) - middle.y ) / scale.y ) - TentArea( ( float( first.y + j ) - middle.y ) / scale.y );
		if ( down <= 0.0 ) continue;
		[unroll] for ( int i = 0; i < TENT_MOST; ++i )
			if ( across[i] > 0.0 )
				light += max( 0, g_tTentSource.Load( int3( clamp( first + int2( i, j ), 0, size - 1 ), 0 ) ).rgb ) * ( across[i] * down );
	}
	return light;
}

[numthreads( 8, 8, 1 )]
[shader( "compute" )] void MainCs( uint2 vDispatchId : SV_DispatchThreadID )
{
	int2 at = int2( vDispatchId );
	if ( any( at >= int2( g_vTentOutputSize ) ) ) return;
	float2 scale = g_vTentInputSize / g_vTentOutputSize;
	g_tTentOutput[at] = float4( TentResolve( ( float2( at ) + 0.5 ) * scale, scale, int2( g_vTentInputSize ) ), 1.0 );
}
