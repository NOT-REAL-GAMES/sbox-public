// kru_spatial_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "KRU spatial upscale passes";
//
// KRU 27's live spatial upscaler (app/scale.hlsl in the KRU source), as compute passes over the scene's HDR colour.
// KRU works on the square root of SDR light. The scene's linear HDR colour is exposed and brought into [0, 1) by a
// reversible tonemap first, and the last pass undoes both, so what follows the upscaler still gets linear HDR.
//
// The upscaler runs, in order (BorealisVulkanUpscaler.Kru):
//   LEVEL     source  -> levels    the source in KRU's levels once, at the render size, for the passes that read it
//   PLANE     source  -> image A   limited plane with cubic support and a thin-stroke peak fit, at the display size
//   DIFFUSE   A       -> image B   edge-aware diffusion
//   RESIDUAL  B       -> error     what B lost against the source, integrated over each source pixel's exact area
//   CORRECT   B+error -> A         diffusion of B with the error added back
//   RESIDUAL  A       -> error
//   LIFT      A+error -> output    the error added back once more, back to linear HDR

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"

	DynamicCombo( D_KRU_PASS, 0..5, Sys( ALL ) );

#define KRU_PLANE 0
#define KRU_DIFFUSE 1
#define KRU_RESIDUAL 2
#define KRU_CORRECT 3
#define KRU_LIFT 4
#define KRU_LEVEL 5

float2 g_vKruInputSize	< Attribute( "KruInputSize" ); >;
float2 g_vKruOutputSize	< Attribute( "KruOutputSize" ); >;
float g_flKruExposure	< Attribute( "KruExposure" ); Default( 1.0f ); >;

// The scene's colour at the render size, linear HDR
Texture2D<float4>	g_tKruSource	< Attribute( "KruSource" ); SrgbRead( false ); >;
// The source in KRU's levels, at the render size (LEVEL writes it)
Texture2D<float4>	g_tKruLevels	< Attribute( "KruLevels" ); SrgbRead( false ); >;
// A working image at the display size, in KRU's levels
Texture2D<float4>	g_tKruImage		< Attribute( "KruImage" ); SrgbRead( false ); >;
// The error at the render size, in KRU's levels
Texture2D<float4>	g_tKruError		< Attribute( "KruError" ); SrgbRead( false ); >;
RWTexture2D<float4>	g_tKruOutput	< Attribute( "KruOutput" ); >;

SamplerState g_sKruLinearClamp < Filter( BILINEAR ); AddressU( CLAMP ); AddressV( CLAMP ); >;

float KruExposure() { return g_flKruExposure > 0.0f ? g_flKruExposure : 1.0f; }

// Exposed HDR light into [0, 1) and back, by its brightest channel, so hues keep their ratios
float3 KruCompress( float3 c )
{
	c = max( 0.0, c * KruExposure() );
	return c / ( 1.0 + max( c.r, max( c.g, c.b ) ) );
}

float3 KruExpand( float3 c )
{
	c = max( 0.0, c );
	return c / ( max( 1.0 - max( c.r, max( c.g, c.b ) ), 1.0 / 65504.0 ) * KruExposure() );
}

// A source pixel in KRU's levels: the square root of its light
float3 KruLevel( int2 p )
{
	p = clamp( p, 0, int2( g_vKruInputSize ) - 1 );
#if D_KRU_PASS == KRU_LEVEL
	return sqrt( KruCompress( g_tKruSource.Load( int3( p, 0 ) ).rgb ) );
#else
	return g_tKruLevels.Load( int3( p, 0 ) ).rgb;
#endif
}

// Match the FP16 intermediate that was stored between correction and diffusion
float3 KruHalfRound( float3 v ) { return f16tof32( f32tof16( v ) ); }

float3 KruErrorAt( int2 k )
{
	return g_tKruError.SampleLevel( g_sKruLinearClamp, ( float2( k ) + 0.5 ) / g_vKruOutputSize, 0 ).rgb;
}

float4 KruCubic( float x )
{
	float4 d = float4( x + 1, x, 1 - x, 2 - x );
	float4 a = float4( -0.75, 1.25, 1.25, -0.75 );
	float4 b = float4( 3.75, -2.25, -2.25, 3.75 );
	return ( ( a * d + b ) * d + float4( -6, 0, 0, -6 ) ) * d + float4( 3, 1, 1, 3 );
}

float3 KruInterpolate( float2 src )
{
	int2 base = int2( floor( src ) );
	float4 wx = KruCubic( frac( src.x ) ), wy = KruCubic( frac( src.y ) );
	float3 sum = 0;
	[unroll] for ( int j = 0; j < 4; j++ )
		[unroll] for ( int i = 0; i < 4; i++ )
			sum += KruLevel( base + int2( i - 1, j - 1 ) ) * wx[i] * wy[j];
	return sum;
}

float3 KruSlope( float3 m, float3 a, float3 b )
{
	float3 u = m - a, v = b - m;
	return ( u * v > 0 ) * sign( u ) * min( 2 * min( abs( u ), abs( v ) ), 0.5 * abs( u + v ) );
}

// KRU's limited plane with cubic support and a local thin-stroke fit. The centre sample anchors a compact line or peak.
float3 KruPlane( int2 pixel )
{
	float2 q = ( float2( pixel ) + 0.5 ) * g_vKruInputSize / g_vKruOutputSize;
	int2 k = int2( q );
	float2 d = frac( q ) - 0.5;
	float3 a = KruLevel( k ), l = KruLevel( k - int2( 1, 0 ) ), r = KruLevel( k + int2( 1, 0 ) );
	float3 t = KruLevel( k - int2( 0, 1 ) ), b = KruLevel( k + int2( 0, 1 ) );
	float3 v = a + KruSlope( a, l, r ) * d.x + KruSlope( a, t, b ) * d.y;
	float3 base = max( 0, lerp( KruInterpolate( q - 0.5 ), v, 0.8 ) );
	float3 x = a - clamp( a, min( l, r ), max( l, r ) ), y = a - clamp( a, min( t, b ), max( t, b ) );
	float3 peak = x * ( 0.5 - 6 * d.x * d.x ) + y * ( 0.5 - 6 * d.y * d.y );
	return saturate( base + 0.45 * peak );
}

float3 KruNeighbor( int2 k )
{
	k = clamp( k, 0, int2( g_vKruOutputSize ) - 1 );
	float3 v = g_tKruImage.Load( int3( k, 0 ) ).rgb;
#if D_KRU_PASS == KRU_CORRECT
	v = KruHalfRound( max( 0, v + 0.95 * KruErrorAt( k ) ) );
#endif
	return v;
}

// Edge-aware diffusion: each neighbour pulls by the inverse of its squared difference
float3 KruDiffuse( int2 k )
{
	float3 a = KruNeighbor( k ), sum = 0;
	float mass = 0;
	const int2 off[4] = { int2( -1, 0 ), int2( 1, 0 ), int2( 0, -1 ), int2( 0, 1 ) };
	[unroll] for ( int i = 0; i < 4; i++ )
	{
		float3 d = KruNeighbor( k + off[i] ) - a;
		float w = rcp( 0.000625 + dot( d, d ) / 3 );
		sum += d * w;
		mass += w;
	}
	return max( 0, a + 0.65 * sum / mass );
}

// What the display-size image lost against one source pixel, over the output pixels' exact overlaps with it
float3 KruResidual( int2 p )
{
	float2 ratio = g_vKruOutputSize / g_vKruInputSize;
	float2 lo = float2( p ) * ratio, hi = lo + ratio;
	float3 sum = 0;
	[loop] for ( int y = int( lo.y ); y < ceil( hi.y ); y++ )
		[loop] for ( int x = int( lo.x ); x < ceil( hi.x ); x++ )
		{
			float2 a = float2( x, y );
			float2 weight = min( hi, a + 1 ) - max( lo, a );
			float3 v = g_tKruImage.Load( int3( min( int2( x, y ), int2( g_vKruOutputSize ) - 1 ), 0 ) ).rgb;
			sum += v * v * ( weight.x * weight.y );
		}
	return KruLevel( p ) - sqrt( max( 0, sum / ( ratio.x * ratio.y ) ) );
}

[numthreads( 8, 8, 1 )]
[shader( "compute" )] void MainCs( uint2 vDispatchId : SV_DispatchThreadID )
{
	int2 k = int2( vDispatchId );
#if D_KRU_PASS == KRU_LEVEL
	if ( any( k >= int2( g_vKruInputSize ) ) ) return;
	g_tKruOutput[k] = float4( KruLevel( k ), 1 );
#elif D_KRU_PASS == KRU_RESIDUAL
	if ( any( k >= int2( g_vKruInputSize ) ) ) return;
	g_tKruOutput[k] = float4( KruResidual( k ), 1 );
#else
	if ( any( k >= int2( g_vKruOutputSize ) ) ) return;
	#if D_KRU_PASS == KRU_PLANE
		g_tKruOutput[k] = float4( KruPlane( k ), 1 );
	#elif D_KRU_PASS == KRU_LIFT
		float3 v = max( 0, g_tKruImage.Load( int3( k, 0 ) ).rgb + 0.95 * KruErrorAt( k ) );
		g_tKruOutput[k] = float4( KruExpand( v * v ), 1 );
	#else
		g_tKruOutput[k] = float4( KruDiffuse( k ), 1 );
	#endif
#endif
}
