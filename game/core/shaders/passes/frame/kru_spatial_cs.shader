// kru_spatial_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "KRU spatial and temporal upscale passes";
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
//
// With history (KRU 27's fixed-grid temporal path, native/ops.cu and fixed_ops.cu, without its feature-bank fit), LIFT
// becomes RESOLVE, and three passes run first:
//   WARP       last output -> warp      the last frame's output where this frame's pixels were, and whether depth agrees
//   ERRORS     warp -> res              each source pixel against the warped output's average over its area: the residual
//                                       that brings the history into line with this frame, and how far apart they were
//   CONFIDENCE res -> trust             how far the history can be trusted, and whether it is close enough to go unclamped
//   RESOLVE    A+error, warp+res -> output and the next frame's history
// The light that the temporal passes compare is the tonemapped linear light (KruCompress), KRU's SDR range.
//
// Jittered (r_kru_jitter, an extension of KRU 27, whose grid is fixed): the camera moves by a sub-pixel offset each frame,
// so every pass places the source that offset from the display's grid. ERRORS and CONFIDENCE do not run: a jittered
// sample is meant to differ from the history. RESOLVE instead holds the history to the range of the source samples around
// the pixel and takes more of this frame where its sample fell nearer the pixel's middle.

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"

	DynamicCombo( D_KRU_PASS, 0..9, Sys( ALL ) );

#define KRU_PLANE 0
#define KRU_DIFFUSE 1
#define KRU_RESIDUAL 2
#define KRU_CORRECT 3
#define KRU_LIFT 4
#define KRU_LEVEL 5
#define KRU_WARP 6
#define KRU_ERRORS 7
#define KRU_CONFIDENCE 8
#define KRU_RESOLVE 9

float2 g_vKruInputSize	< Attribute( "KruInputSize" ); >;
float2 g_vKruOutputSize	< Attribute( "KruOutputSize" ); >;
float g_flKruExposure	< Attribute( "KruExposure" ); Default( 1.0f ); >;
// r_kru_debug: RESOLVE shows how much history each pixel took (red), how exact it was (green) and where depth agreed (blue)
int g_nKruDebug			< Attribute( "KruDebug" ); Default( 0 ); >;
// This frame's projection jitter and the last frame's, in source pixels: a source pixel shows what an unjittered frame
// would show that far to its upper left. Zero on the fixed grid.
float2 g_vKruJitter		< Attribute( "KruJitter" ); >;
float2 g_vKruOldJitter	< Attribute( "KruOldJitter" ); >;
int g_nKruJittered		< Attribute( "KruJittered" ); Default( 0 ); >;

// The scene's colour at the render size, linear HDR
Texture2D<float4>	g_tKruSource	< Attribute( "KruSource" ); SrgbRead( false ); >;
// The source in KRU's levels, at the render size (LEVEL writes it)
Texture2D<float4>	g_tKruLevels	< Attribute( "KruLevels" ); SrgbRead( false ); >;
// A working image at the display size, in KRU's levels
Texture2D<float4>	g_tKruImage		< Attribute( "KruImage" ); SrgbRead( false ); >;
// The error at the render size, in KRU's levels
Texture2D<float4>	g_tKruError		< Attribute( "KruError" ); SrgbRead( false ); >;
RWTexture2D<float4>	g_tKruOutput	< Attribute( "KruOutput" ); >;

// Temporal inputs. Motion is to the last frame, in source pixels, with view depth in z (kru_motion); the last frame's
// is the same of the frame before. History is the last frame's output, linear HDR at the display size.
Texture2D<float4>	g_tKruMotion	< Attribute( "KruMotion" ); SrgbRead( false ); >;
Texture2D<float4>	g_tKruOldMotion	< Attribute( "KruOldMotion" ); SrgbRead( false ); >;
Texture2D<float4>	g_tKruHistory	< Attribute( "KruHistory" ); SrgbRead( false ); >;
// The warped history (compressed light, live in alpha), the residual (rgb) and error (alpha), and trust and exactness
Texture2D<float4>	g_tKruWarp		< Attribute( "KruWarp" ); SrgbRead( false ); >;
Texture2D<float4>	g_tKruRes		< Attribute( "KruRes" ); SrgbRead( false ); >;
Texture2D<float4>	g_tKruTrust		< Attribute( "KruTrust" ); SrgbRead( false ); >;
// RESOLVE's second output: this frame's output kept for the next one
RWTexture2D<float4>	g_tKruNextHistory	< Attribute( "KruNextHistory" ); >;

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

// A display pixel's middle in the source's pixels
float2 KruSourceAt( int2 pixel )
{
	return ( float2( pixel ) + 0.5 ) * g_vKruInputSize / g_vKruOutputSize + g_vKruJitter;
}

float3 KruErrorAt( int2 k )
{
	return g_tKruError.SampleLevel( g_sKruLinearClamp, KruSourceAt( k ) / g_vKruInputSize, 0 ).rgb;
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
	float2 q = KruSourceAt( pixel );
	int2 k = int2( floor( q ) );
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
	float2 lo = ( float2( p ) - g_vKruJitter ) * ratio, hi = lo + ratio;
	float3 sum = 0;
	[loop] for ( int y = int( floor( lo.y ) ); y < ceil( hi.y ); y++ )
		[loop] for ( int x = int( floor( lo.x ) ); x < ceil( hi.x ); x++ )
		{
			float2 a = float2( x, y );
			float2 weight = min( hi, a + 1 ) - max( lo, a );
			float3 v = g_tKruImage.Load( int3( clamp( int2( x, y ), 0, int2( g_vKruOutputSize ) - 1 ), 0 ) ).rgb;
			sum += v * v * ( weight.x * weight.y );
		}
	return KruLevel( p ) - sqrt( max( 0, sum / ( ratio.x * ratio.y ) ) );
}

// The source pixel under a display pixel
int2 KruCell( int2 p )
{
	return clamp( int2( floor( KruSourceAt( p ) ) ), 0, int2( g_vKruInputSize ) - 1 );
}

float KruBlend( float a, float b, float t ) { return a + ( b - a ) * t; }

// The last output where display pixel p was, bilinear, in compressed light; alpha is whether depth agrees there
float4 KruWarp( int2 p )
{
	float2 scale = g_vKruOutputSize / g_vKruInputSize;
	int2 k = KruCell( p );
	float4 m = g_tKruMotion.Load( int3( k, 0 ) );
	// The motion was measured between two jittered frames: less their jitters, it is the picture's own
	float2 at = float2( p ) + ( m.xy + g_vKruJitter - g_vKruOldJitter ) * scale;
	float2 clamped = clamp( at, 0, g_vKruOutputSize - 1 );
	int2 past = clamp( int2( floor( ( clamped + 0.5 ) / scale + g_vKruOldJitter ) ), 0, int2( g_vKruInputSize ) - 1 );
	float oldZ = g_tKruOldMotion.Load( int3( past, 0 ) ).z;
	bool live = all( at >= -0.5 ) && all( at < g_vKruOutputSize - 0.5 );
	if ( g_nKruJittered != 0 )
	{
		// At a silhouette the jitter moves a pixel between the two surfaces from frame to frame: the history lives where
		// its depth is any that the source samples around the pixel span
		float nearest = m.z, farthest = m.z;
		[unroll] for ( int dy = -1; dy <= 1; dy++ )
			[unroll] for ( int dx = -1; dx <= 1; dx++ )
			{
				float z = g_tKruMotion.Load( int3( clamp( k + int2( dx, dy ), 0, int2( g_vKruInputSize ) - 1 ), 0 ) ).z;
				nearest = min( nearest, z );
				farthest = max( farthest, z );
			}
		live = live && oldZ >= 0.95 * nearest && oldZ <= 1.05 * farthest;
	}
	else
	{
		live = live && abs( m.z - oldZ ) <= 0.05 * m.z;
	}

	int2 p0 = int2( clamped ), p1 = min( p0 + 1, int2( g_vKruOutputSize ) - 1 );
	float2 f = clamped - p0;
	float3 a = KruCompress( g_tKruHistory.Load( int3( p0, 0 ) ).rgb ), b = KruCompress( g_tKruHistory.Load( int3( p1.x, p0.y, 0 ) ).rgb );
	float3 c = KruCompress( g_tKruHistory.Load( int3( p0.x, p1.y, 0 ) ).rgb ), d = KruCompress( g_tKruHistory.Load( int3( p1, 0 ) ).rgb );
	return float4( lerp( lerp( a, b, f.x ), lerp( c, d, f.x ), f.y ), live ? 1 : 0 );
}

// A source pixel against the warped history's average over its exact area: the residual that brings the history into line
// with it, and their greatest difference in KRU's levels
float4 KruErrors( int2 k )
{
	float2 ratio = g_vKruOutputSize / g_vKruInputSize;
	float2 lo = ( float2( k ) - g_vKruJitter ) * ratio, hi = lo + ratio;
	float3 sum = 0;
	[loop] for ( int y = int( floor( lo.y ) ); y < ceil( hi.y ); y++ )
		[loop] for ( int x = int( floor( lo.x ) ); x < ceil( hi.x ); x++ )
		{
			float2 a = float2( x, y );
			float2 weight = min( hi, a + 1 ) - max( lo, a );
			sum += g_tKruWarp.Load( int3( clamp( int2( x, y ), 0, int2( g_vKruOutputSize ) - 1 ), 0 ) ).rgb * ( weight.x * weight.y );
		}
	float3 prediction = max( 0, sum / ( ratio.x * ratio.y ) );
	float3 level = KruLevel( k ), light = level * level;
	float3 gap = abs( sqrt( prediction ) - level );
	return float4( light - prediction, max( gap.r, max( gap.g, gap.b ) ) );
}

// Trust falls to nothing as the 3x3 error reaches 0.025; the clamp to the spatial result relaxes as it nears nought
float4 KruConfidence( int2 k )
{
	float e = 0;
	[unroll] for ( int dy = -1; dy <= 1; dy++ )
		[unroll] for ( int dx = -1; dx <= 1; dx++ )
			e = max( e, g_tKruRes.Load( int3( clamp( k + int2( dx, dy ), 0, int2( g_vKruInputSize ) - 1 ), 0 ) ).a );
	e = max( g_tKruRes.Load( int3( k, 0 ) ).a, 0.65 * e );
	float a = e / 0.025;
	return float4( saturate( 1 - a * a ), saturate( 1 - e * 250 ), 0, 1 );
}

// The spatial result at display pixel q, in KRU's levels
float3 KruLifted( int2 q )
{
	q = clamp( q, 0, int2( g_vKruOutputSize ) - 1 );
	return max( 0, g_tKruImage.Load( int3( q, 0 ) ).rgb + 0.95 * KruErrorAt( q ) );
}

// Jittered: how much of this frame a pixel takes, from least where its sample fell far off to most where it fell on the
// pixel's middle, falling off over this many source pixels
#define KRU_JITTER_LEAST 0.05
#define KRU_JITTER_MOST 0.30
#define KRU_JITTER_SIGMA 0.35

// The spatial result blended with the history brought into line with this frame, held to the spatial neighbourhood
// unless the history was exact
float3 KruResolve( int2 p, out float3 debug )
{
	float3 r = KruLifted( p );
	float3 light = r * r;
	float4 warp = g_tKruWarp.Load( int3( p, 0 ) );

	if ( g_nKruJittered != 0 )
	{
		// How near this frame's sample fell to the pixel's middle, in source pixels
		float2 q = KruSourceAt( p );
		int2 cell = int2( floor( q ) );
		float2 away = q - ( float2( cell ) + 0.5 );
		float near = exp( -dot( away, away ) / ( 2.0 * KRU_JITTER_SIGMA * KRU_JITTER_SIGMA ) );
		float take = lerp( KRU_JITTER_LEAST, KRU_JITTER_MOST, near );
		debug = float3( ( 1 - take ) * warp.a, near, warp.a );
		if ( warp.a <= 0 ) return light;

		// The history held to what the source samples around the pixel span, with this frame's own result
		float3 least = light, most = light;
		[unroll] for ( int dy = -1; dy <= 1; dy++ )
			[unroll] for ( int dx = -1; dx <= 1; dx++ )
			{
				float3 level = KruLevel( cell + int2( dx, dy ) );
				least = min( least, level * level );
				most = max( most, level * level );
			}
		return lerp( clamp( warp.rgb, least, most ), light, take );
	}

	int2 k = KruCell( p );
	float2 trust = g_tKruTrust.Load( int3( k, 0 ) ).xy;
	float t = 0.65 * trust.x * warp.a;
	debug = float3( t / 0.65, trust.y, warp.a );
	if ( t <= 0 ) return light;

	float3 history = warp.rgb + g_tKruRes.SampleLevel( g_sKruLinearClamp, KruSourceAt( p ) / g_vKruInputSize, 0 ).rgb;
	float3 lo = r, hi = r;
	const int2 off[4] = { int2( -1, 0 ), int2( 1, 0 ), int2( 0, -1 ), int2( 0, 1 ) };
	[unroll] for ( int i = 0; i < 4; i++ )
	{
		float3 g = KruLifted( p + off[i] );
		lo = min( lo, g );
		hi = max( hi, g );
	}
	float3 clipped = lerp( clamp( history, lo * lo, hi * hi ), history, trust.y );
	return lerp( light, max( 0, clipped ), t );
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
#elif D_KRU_PASS == KRU_ERRORS
	if ( any( k >= int2( g_vKruInputSize ) ) ) return;
	g_tKruOutput[k] = KruErrors( k );
#elif D_KRU_PASS == KRU_CONFIDENCE
	if ( any( k >= int2( g_vKruInputSize ) ) ) return;
	g_tKruOutput[k] = KruConfidence( k );
#else
	if ( any( k >= int2( g_vKruOutputSize ) ) ) return;
	#if D_KRU_PASS == KRU_PLANE
		g_tKruOutput[k] = float4( KruPlane( k ), 1 );
	#elif D_KRU_PASS == KRU_LIFT
		float3 v = KruLifted( k );
		float4 result = float4( KruExpand( v * v ), 1 );
		g_tKruOutput[k] = result;
		g_tKruNextHistory[k] = result;
	#elif D_KRU_PASS == KRU_WARP
		g_tKruOutput[k] = KruWarp( k );
	#elif D_KRU_PASS == KRU_RESOLVE
		float3 debug;
		float4 result = float4( KruExpand( KruResolve( k, debug ) ), 1 );
		// The history keeps the picture while the debug view is shown
		g_tKruOutput[k] = g_nKruDebug != 0 ? float4( debug / KruExposure(), 1 ) : result;
		g_tKruNextHistory[k] = result;
	#else
		g_tKruOutput[k] = float4( KruDiffuse( k ), 1 );
	#endif
#endif
}
