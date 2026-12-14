// split_rc_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
//
// Split Radiance Cascades, after Freeman, Sannikov and Pitt-Francis, "Split Radiance Cascades: Real-Time Global
// Illumination via Sparse Radiance Probes" (arXiv 2607.20384). Borealis.SplitRadianceCascades dispatches the passes in
// order. Where the paper traces rays against the scene, these march the depth chain and read the last lit frame, so a
// ray that leaves the screen or passes behind something deposits only as far as it's known to be clear, and what the
// cascades can't resolve is left to the ambient light the surface had (the result's alpha).
// HEADER: DevShader = true;
// HEADER: Description = "Split Radiance Cascades: diffuse global illumination from sparse world-space radiance probes, filled by rays split into cascade intervals.";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"

#include "sbox/view.slangh"
#include "sbox/math.slangh"
#include "sbox/samplers.slangh"
#include "sbox/classes/depth.slangh"
#include "sbox/classes/motion.slangh"
#include "sbox/classes/split_rc.slangh"

// Per probe: every record free, every index in the free list
#define PASS_RESET 0
// Per hashmap slot, where the device can't fill a buffer
#define PASS_CLEAR_HASH 1
// Per probe: free the ones long unused, put the rest back in their cascade's hashmap (algorithm 1's maps, made again
// every frame)
#define PASS_MAINTAIN 2
// Per ray: the cascade 0 probe nearest its surface (algorithm 1, lines 3 to 5)
#define PASS_INSERT_PIXELS 3
// Per hashmap slot: a probe for each key that has none
#define PASS_ALLOCATE 4
// Per ray: count it for its probe (algorithm 3, lines 4 to 6)
#define PASS_COUNT_PIXELS 5
// Per probe: the nearest probe of the cascade above (algorithm 1, lines 6 to 8)
#define PASS_INSERT_UP 6
// Per probe: find the probes above it, and count its rays for the nearest (algorithm 3, lines 7 to 9)
#define PASS_COUNT_UP 7
// One thread: where each top cascade probe's rays start in the sequence (algorithm 3, lines 10 to 14)
#define PASS_OFFSETS_TOP 8
// Per probe: where each of its children's rays start within its own (algorithm 3, lines 15 to 20)
#define PASS_OFFSETS_DOWN 9
// Per ray: trace it and deposit its intervals (section 5; algorithm 3, lines 21 to 28)
#define PASS_TRACE 10
// Per probe direction: merge with the cascade above (equation 7)
#define PASS_MERGE 11
// Per atlas texel: cascade 0's cones into irradiance (section 6, Shading)
#define PASS_IRRADIANCE 12
// Per pixel: the irradiance at its surface, with cascade -1 (sections 6 and 7.1)
#define PASS_RESOLVE 13

DynamicCombo( D_PASS, 0..13, Sys( ALL ) );

// 0: screen space, 1: software BVH fallback, 2: hardware ray query
DynamicCombo( D_TRACE_BACKEND, 0..2, Sys( ALL ) );
DynamicComboRule( Requires1( D_TRACE_BACKEND, D_PASS == 10 ) );

#define TRACE_SOFTWARE 1
#define TRACE_RAY_QUERY 2

// Each pixel's triangle's normal where the frame has them (IdsNormalsLayer), w 1 where the pixel has one
Texture2D<float4> g_tIdsNormals < Attribute( "BorealisIdsNormals" ); SrgbRead( false ); >;
int g_nIdsNormals < Attribute( "BorealisIdsNormalsOn" ); Default( 0 ); >;

#if D_PASS == PASS_TRACE
	// The last frame as lit, sky included, the size of the view's target
	Texture2D<float4> g_tRcHistory < Attribute( "SplitRcHistory" ); SrgbRead( false ); >;

	#if D_TRACE_BACKEND == TRACE_SOFTWARE
		#include "sbox/classes/bvh.slangh"

		// Each of the tree's triangles' albedo, eight bits each of red, green and blue, and in y the light it gives off as
		// RGB9E5 (GlobalIlluminationSceneSystem.TraceSurface)
		StructuredBuffer<uint2> g_RcTriangleColours < Attribute( "SplitRcTriangleColours" ); >;
	#elif D_TRACE_BACKEND == TRACE_RAY_QUERY
		RaytracingAccelerationStructure g_RcRayTracingScene : register( t0, space3 );
		StructuredBuffer<float4> g_RcRayTracingNormals < Attribute( "SplitRcRayTracingNormals" ); >;
		// The same for each of the scene's triangles
		StructuredBuffer<uint2> g_RcRayTracingColors < Attribute( "SplitRcRayTracingColors" ); >;
	#endif
#endif

#if D_PASS == PASS_IRRADIANCE
	RWTexture2D<float4> g_RcAtlasOut < Attribute( "SplitRcAtlasOut" ); >;
#endif

#if D_PASS == PASS_RESOLVE
	Texture2D<float4> g_tRcAtlas < Attribute( "SplitRcAtlas" ); SrgbRead( false ); >;
	float g_flRcIntensity < Attribute( "SplitRcIntensity" ); Default( 1.0f ); >;

	// The viewport's indirect diffuse light: what the cascades resolved, and in alpha how much of the hemisphere that is
	RWTexture2D<float4> g_RcOut < Attribute( "SplitRcOut" ); >;
#endif

// A pass over probes or slots is dispatched 65536 threads wide and as many rows as it needs
uint RcLinear( uint3 vThreadId ) { return vThreadId.y * 65536u + vThreadId.x; }

uint RcCascade() { return (uint)g_Rc.Frame.w; }

bool RcUsedThisFrame( uint nProbeAt )
{
	return g_RcProbes.Load( nProbeAt + RC_PROBE_KEY ) != 0u && g_RcProbes.Load( nProbeAt + RC_PROBE_USED ) == RcFrame();
}

//
// Surfaces, from the depth chain
//

// The geometric normal at a pixel: its triangle's, or from the depth around it, taking the nearer neighbour on each axis
// so it doesn't cross a silhouette (as gtao_cs)
float3 RcNormal( int2 vPixel, float3 vCentre )
{
	int2 vLimit = int2( g_vViewportSize.xy ) - 1;
	if ( g_nIdsNormals != 0 )
	{
		float4 vFromIds = g_tIdsNormals.Load( int3( vPixel, 0 ) );
		if ( vFromIds.w > 0 )
			return vFromIds.xyz;
	}

	float3 l = Depth::GetWorldPosition( max( vPixel - int2( 1, 0 ), 0 ) + 0.5 );
	float3 r = Depth::GetWorldPosition( min( vPixel + int2( 1, 0 ), vLimit ) + 0.5 );
	float3 u = Depth::GetWorldPosition( max( vPixel - int2( 0, 1 ), 0 ) + 0.5 );
	float3 d = Depth::GetWorldPosition( min( vPixel + int2( 0, 1 ), vLimit ) + 0.5 );
	float3 c = vCentre;
	bool bLeft = vPixel.x == vLimit.x || ( vPixel.x > 0 && dot( c - l, c - l ) < dot( r - c, r - c ) );
	bool bUp = vPixel.y == vLimit.y || ( vPixel.y > 0 && dot( c - u, c - u ) < dot( d - c, d - c ) );
	float3 n = cross( bLeft ? c - l : r - c, bUp ? c - u : d - c );
	n = -n * rsqrt( max( dot( n, n ), 1e-20 ) );
	return dot( n, g_vCameraPositionWs - c ) < 0 ? -n : n;
}

// The surface at a pixel of the viewport. False for the sky.
bool RcSurface( int2 vPixel, out float3 vPositionWs, out float3 vNormalWs )
{
	vPositionWs = 0;
	vNormalWs = float3( 0, 0, 1 );
	if ( any( vPixel < 0 ) || any( vPixel >= int2( g_vViewportSize.xy ) ) )
		return false;
	if ( Depth::GetNormalized( vPixel + 0.5 ) <= 0.0 )
		return false;

	vPositionWs = Depth::GetWorldPosition( vPixel + 0.5 );
	vNormalWs = RcNormal( vPixel, vPositionWs );
	return true;
}

// A ray's surface and the cascade 0 probe nearest it. In the overlap of two LODs a ray goes to one or the other by how
// far in it is, so both hold probes to blend between. The same for every pass of a frame.
bool RcRayProbe( uint2 vRay, out float3 vPositionWs, out float3 vNormalWs, out uint nLod, out uint nKey )
{
	nLod = 0;
	nKey = 0;
	int2 vPixel = int2( vRay ) * g_Rc.Frame.z + g_Rc.Ray.xy;
	if ( !RcSurface( vPixel, vPositionWs, vNormalWs ) )
		return false;

	float flBlend;
	RcSelectLod( vPositionWs, nLod, flBlend );
	if ( RcRandomFloat( uint2( vPixel ), RcFrame() ) < flBlend )
		nLod++;

	nKey = RcMakeKey( RcCell( vPositionWs, 0u, nLod ), 0u, nLod );
	return true;
}

#if D_PASS == PASS_RESET

	[numthreads( 64, 1, 1 )]
	[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
	{
		uint nCascade = RcCascade();
		uint nProbe = RcLinear( vThreadId );
		uint nPool = RcPool( nCascade );
		if ( nProbe >= nPool )
			return;

		uint nAt = RcProbeAt( nCascade, nProbe );
		for ( uint i = 0; i < RC_PROBE_BYTES; i += 4u )
			g_RcProbes.Store( nAt + i, i >= RC_PROBE_PARENTS ? RC_NONE : 0u );

		// The lowest indices go first
		uint nFree = RcFreeAt( nCascade );
		g_RcFree.Store( nFree + 4u + nProbe * 4u, nPool - 1u - nProbe );
		if ( nProbe == 0u )
			g_RcFree.Store( nFree, nPool );
	}

#elif D_PASS == PASS_CLEAR_HASH

	[numthreads( 64, 1, 1 )]
	[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
	{
		uint nSlot = RcLinear( vThreadId );
		if ( nSlot >= RcProbeBase( RC_CASCADES ) * 2u )
			return;

		g_RcHash.Store( nSlot * 8u, 0u );
		g_RcHash.Store( nSlot * 8u + 4u, RC_NONE );
	}

#elif D_PASS == PASS_MAINTAIN

	[numthreads( 64, 1, 1 )]
	[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
	{
		uint nCascade = RcCascade();
		uint nProbe = RcLinear( vThreadId );
		uint nPool = RcPool( nCascade );
		if ( nProbe >= nPool )
			return;

		uint nAt = RcProbeAt( nCascade, nProbe );
		uint nKey = g_RcProbes.Load( nAt + RC_PROBE_KEY );
		if ( nKey == 0u )
			return;

		// A pool that's nearly full keeps only what the last frame used
		uint nFree = g_RcFree.Load( RcFreeAt( nCascade ) );
		uint nMaxAge = (int)nFree < (int)( nPool / 8u ) ? 1u : (uint)g_Rc.Frame.y;
		uint nAge = RcFrame() - g_RcProbes.Load( nAt + RC_PROBE_USED );
		if ( nAge > nMaxAge || !RcInsert( nCascade, nKey, nProbe ) )
		{
			g_RcProbes.Store( nAt + RC_PROBE_KEY, 0u );
			RcPushFree( nCascade, nProbe );
			return;
		}

		g_RcProbes.Store( nAt + RC_PROBE_RAYS, 0u );
	}

#elif D_PASS == PASS_INSERT_PIXELS

	[numthreads( 8, 8, 1 )]
	[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
	{
		if ( any( vThreadId.xy >= uint2( g_Rc.Size.zw ) ) )
			return;

		float3 vPositionWs, vNormalWs;
		uint nLod, nKey;
		if ( RcRayProbe( vThreadId.xy, vPositionWs, vNormalWs, nLod, nKey ) )
			RcInsert( 0u, nKey, RC_NONE );
	}

#elif D_PASS == PASS_ALLOCATE

	[numthreads( 64, 1, 1 )]
	[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
	{
		uint nCascade = RcCascade();
		uint nSlot = RcLinear( vThreadId );
		if ( nSlot >= RcHashSlots( nCascade ) )
			return;

		uint nAt = RcHashAt( nCascade, nSlot );
		uint nKey = g_RcHash.Load( nAt );
		if ( nKey == 0u || g_RcHash.Load( nAt + 4u ) != RC_NONE )
			return;

		// A full pool leaves the key without a probe: lookups of it find none, and its pixels blend what's around them
		uint nProbe;
		if ( !RcPopFree( nCascade, nProbe ) )
			return;

		g_RcHash.Store( nAt + 4u, nProbe );

		uint nProbeAt = RcProbeAt( nCascade, nProbe );
		g_RcProbes.Store( nProbeAt + RC_PROBE_KEY, nKey );
		g_RcProbes.Store( nProbeAt + RC_PROBE_USED, RcFrame() );
		g_RcProbes.Store( nProbeAt + RC_PROBE_RAYS, 0u );
		g_RcProbes.Store( nProbeAt + RC_PROBE_OFFSET, 0u );
		for ( uint i = 0; i < 8u; i++ )
			g_RcProbes.Store( nProbeAt + RC_PROBE_PARENTS + i * 4u, RC_NONE );

		// No history: whatever had the probe before is not this place
		uint nAccumAt = RcAccumAt( nCascade, nProbe, 0u );
		uint nWords = RcDirs( nCascade ) * ( RC_ACCUM_BYTES / 4u );
		for ( uint w = 0; w < nWords; w++ )
			g_RcAccum.Store( nAccumAt + w * 4u, 0u );
	}

#elif D_PASS == PASS_COUNT_PIXELS

	[numthreads( 8, 8, 1 )]
	[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
	{
		if ( any( vThreadId.xy >= uint2( g_Rc.Size.zw ) ) )
			return;

		float3 vPositionWs, vNormalWs;
		uint nLod, nKey;
		if ( !RcRayProbe( vThreadId.xy, vPositionWs, vNormalWs, nLod, nKey ) )
			return;

		uint nProbe = RcFind( 0u, nKey );
		if ( nProbe == RC_NONE )
			return;

		uint nAt = RcProbeAt( 0u, nProbe );
		uint nOld;
		g_RcProbes.Store( nAt + RC_PROBE_USED, RcFrame() );
		g_RcProbes.InterlockedAdd( nAt + RC_PROBE_RAYS, 1u, nOld );
	}

#elif D_PASS == PASS_INSERT_UP

	[numthreads( 64, 1, 1 )]
	[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
	{
		uint nCascade = RcCascade();
		uint nProbe = RcLinear( vThreadId );
		if ( nProbe >= RcPool( nCascade ) )
			return;

		uint nAt = RcProbeAt( nCascade, nProbe );
		if ( RcUsedThisFrame( nAt ) )
			RcInsert( nCascade + 1u, RcParentKey( g_RcProbes.Load( nAt + RC_PROBE_KEY ), nCascade ), RC_NONE );
	}

#elif D_PASS == PASS_COUNT_UP

	[numthreads( 64, 1, 1 )]
	[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
	{
		uint nCascade = RcCascade();
		uint nProbe = RcLinear( vThreadId );
		if ( nProbe >= RcPool( nCascade ) )
			return;

		uint nAt = RcProbeAt( nCascade, nProbe );
		if ( !RcUsedThisFrame( nAt ) )
			return;

		// The probes above that exist, of the eight around this one: merging interpolates between them alone (the sparse
		// trilinear interpolation of section 4)
		uint nKey = g_RcProbes.Load( nAt + RC_PROBE_KEY );
		int3 vCell = RcKeyCell( nKey );
		uint nLod = RcKeyLod( nKey );
		for ( uint i = 0; i < 8u; i++ )
		{
			uint nParent = RcFind( nCascade + 1u, RcMakeKey( RcParentCell( vCell, i ), nCascade + 1u, nLod ) );
			g_RcProbes.Store( nAt + RC_PROBE_PARENTS + i * 4u, nParent );

			// The nearest takes this probe's rays as its own, so its directions fill as evenly
			if ( i == 0u && nParent != RC_NONE )
			{
				uint nParentAt = RcProbeAt( nCascade + 1u, nParent );
				uint nOld;
				g_RcProbes.Store( nParentAt + RC_PROBE_USED, RcFrame() );
				g_RcProbes.InterlockedAdd( nParentAt + RC_PROBE_RAYS, g_RcProbes.Load( nAt + RC_PROBE_RAYS ), nOld );
			}
		}
	}

#elif D_PASS == PASS_OFFSETS_TOP

	[numthreads( 64, 1, 1 )]
	[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
	{
		if ( RcLinear( vThreadId ) != 0u )
			return;

		uint nCascade = RC_CASCADES - 1u;
		uint nPool = RcPool( nCascade );
		uint nOffset = 0;
		for ( uint i = 0; i < nPool; i++ )
		{
			uint nAt = RcProbeAt( nCascade, i );
			if ( !RcUsedThisFrame( nAt ) )
				continue;

			g_RcProbes.Store( nAt + RC_PROBE_OFFSET, nOffset );
			nOffset += g_RcProbes.Load( nAt + RC_PROBE_RAYS );
		}
	}

#elif D_PASS == PASS_OFFSETS_DOWN

	// The dispatch's cascade is the parents'; their children are in the one below
	[numthreads( 64, 1, 1 )]
	[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
	{
		uint nCascade = RcCascade();
		uint nProbe = RcLinear( vThreadId );
		if ( nCascade == 0u || nProbe >= RcPool( nCascade ) )
			return;

		uint nAt = RcProbeAt( nCascade, nProbe );
		if ( !RcUsedThisFrame( nAt ) )
			return;

		// Probes that share their nearest probe above take consecutive runs of its rays, so its rays are one run of the
		// sequence too
		uint nKey = g_RcProbes.Load( nAt + RC_PROBE_KEY );
		int3 vCell = RcKeyCell( nKey );
		uint nLod = RcKeyLod( nKey );
		uint nOffset = g_RcProbes.Load( nAt + RC_PROBE_OFFSET );
		for ( uint i = 0; i < 8u; i++ )
		{
			int3 vChild = vCell * 2 + int3( i & 1u, ( i >> 1 ) & 1u, ( i >> 2 ) & 1u );
			uint nChild = RcFind( nCascade - 1u, RcMakeKey( vChild, nCascade - 1u, nLod ) );
			if ( nChild == RC_NONE )
				continue;

			uint nChildAt = RcProbeAt( nCascade - 1u, nChild );
			if ( !RcUsedThisFrame( nChildAt ) )
				continue;

			g_RcProbes.Store( nChildAt + RC_PROBE_OFFSET, nOffset );
			nOffset += g_RcProbes.Load( nChildAt + RC_PROBE_RAYS );
		}
	}

#elif D_PASS == PASS_TRACE

	#define RC_TRACE_UNKNOWN 0u
	#define RC_TRACE_HIT 1u
	#define RC_TRACE_SKY 2u

	#define RC_TRACE_STEPS 48u

	// Off the surface, so a ray doesn't start behind its own pixel's depth
	#define RC_RAY_BIAS 0.1

	struct RcTrace
	{
		uint Kind;			// what ended the ray
		float Distance;		// how far along it that was: a hit's distance, or as far as the ray is known to be clear
		float2 Pixel;		// where on screen
	};

	float RcCellExit( float2 vPosition, float2 vDirection, float flCellSize )
	{
		float2 vEdge = ( floor( vPosition / flCellSize ) + ( vDirection > 0 ) ) * flCellSize;
		float2 vDistance = ( vEdge - vPosition ) * sign( vDirection ) / max( abs( vDirection ), 1e-20 );
		return min( vDirection.x == 0 ? 1e30 : vDistance.x, vDirection.y == 0 ? 1e30 : vDistance.y );
	}

	// With clip( s ) = clip0 + s * clipDirection for a unit world direction, the offset on screen is tau = s / w( s ) times
	// the projected direction, so s = tau * w0 / ( 1 - tau * dw )
	float RcWorldDistance( float flTau, float flW, float flDirectionW )
	{
		float flDenominator = 1.0 - flTau * flDirectionW;
		return flDenominator <= 1e-6 ? 1e30 : flTau * flW / flDenominator;
	}

	// March a ray through the depth chain, as ScreenSpace::Trace (sbox/classes/screen_space_trace.slangh) does, but answer
	// how far the ray got and why it stopped: a surface it hit, the sky, or somewhere the screen can't say what's there
	// (off its edge, behind something, in front of the near plane).
	RcTrace RcScreenTrace( float3 vPositionWs, float3 vDirectionWs, float flMaxDistance = 1e30 )
	{
		RcTrace result;
		result.Kind = RC_TRACE_UNKNOWN;
		result.Distance = 0;
		result.Pixel = 0;

		uint nWidth, nHeight, nLevels;
		g_tDepthChain.GetDimensions( 0, nWidth, nHeight, nLevels );
		float2 vScreenSize = float2( nWidth, nHeight );

		float4 vClip = Position4WsToPs( float4( vPositionWs, 1 ) );
		if ( vClip.w <= 0 || vClip.z <= 0 || vClip.z >= vClip.w )
			return result;

		float3 vNdc = vClip.xyz / vClip.w;
		float4 vClipDirection = Position4WsToPs( float4( vDirectionWs, 0 ) );
		// Project the direction analytically: projecting a second point can cross the camera plane
		float3 vDirection = vClipDirection.xyz - vNdc * vClipDirection.w;
		vDirection.xy *= float2( 0.5, -0.5 ) * vScreenSize;
		float flPixelSpeed = max( abs( vDirection.x ), abs( vDirection.y ) );
		if ( flPixelSpeed < 1e-6 || !all( isfinite( vDirection ) ) )
			return result;
		vDirection /= flPixelSpeed;

		// A step of t pixels along the ray is this far along it in the world: screen position is linear in s / w( s )
		#define RC_WORLD_DISTANCE( t ) RcWorldDistance( ( t ) / flPixelSpeed, vClip.w, vClipDirection.w )

		float3 vOrigin = float3( ( vNdc.xy * float2( 0.5, -0.5 ) + 0.5 ) * vScreenSize, vNdc.z );
		float flLimit = vDirection.z == 0 ? 1e30 : ( ( vDirection.z > 0 ? 1 : 0 ) - vOrigin.z ) / vDirection.z;
		// A known world hit bounds the search for closer visible geometry, if the hit is in front of the camera.
		float flRayEnd = 1e30;
		if ( flMaxDistance < 1e29 )
		{
			float flEndW = vClip.w + vClipDirection.w * flMaxDistance;
			if ( flEndW > 0 )
				flRayEnd = ( flMaxDistance / flEndW ) * flPixelSpeed;
		}

		// Skip only the source pixel; the epsilon is in pixels, not a fraction of a coarse cell
		float t = RcCellExit( vOrigin.xy, vDirection.xy, 1 ) + 0.001;
		int nMip = 0;

		[loop]
		for ( uint i = 0; i < RC_TRACE_STEPS; i++ )
		{
			if ( t >= flRayEnd )
			{
				result.Distance = flMaxDistance;
				return result;
			}

			float3 vPos = vOrigin + vDirection * t;
			if ( !all( vPos.xy >= 0 ) || !all( vPos.xy < vScreenSize ) )
			{
				result.Distance = RC_WORLD_DISTANCE( t );
				return result;
			}

			if ( t >= flLimit )
			{
				// Reverse Z: the far plane is depth 0. A ray that got there with nothing in front of it is the sky's, if
				// the sky is what's drawn where it ends
				float2 vEnd = clamp( vOrigin.xy + vDirection.xy * flLimit, 0, vScreenSize - 1 );
				if ( vDirection.z < 0 && g_tDepthChain.Load( int3( vEnd, 0 ) ).y <= 0 )
				{
					result.Kind = RC_TRACE_SKY;
					result.Distance = 1e30;
					result.Pixel = vEnd;
					return result;
				}

				result.Distance = RC_WORLD_DISTANCE( flLimit );
				return result;
			}

			float flCellSize = float( 1u << nMip );
			int2 vCell = int2( vPos.xy / flCellSize );
			// The 2x2 reduction drops odd trailing rows and columns: trace those at a finer mip
			if ( any( vCell >= int2( uint2( nWidth, nHeight ) >> nMip ) ) )
			{
				nMip--;
				continue;
			}

			float flExit = t + RcCellExit( vPos.xy, vDirection.xy, flCellSize );
			float flEnd = min( min( flExit, flLimit ), flRayEnd );
			float flSurfaceZ = Depth::Normalize( g_tDepthChain.Load( int3( vCell, nMip ) ).y );

			// Reverse Z: skip only when the whole segment is in front of the nearest depth
			if ( flSurfaceZ > 0 && min( vPos.z, vOrigin.z + vDirection.z * flEnd ) <= flSurfaceZ )
			{
				if ( nMip > 0 )
				{
					nMip--;
					continue;
				}

				float flHitT = vPos.z <= flSurfaceZ ? t : ( flSurfaceZ - vOrigin.z ) / vDirection.z;
				if ( flHitT < flEnd )
				{
					float3 vHit = vOrigin + vDirection * flHitT;
					float flSurfaceDepth = Depth::Linearize( flSurfaceZ, vHit.xy );
					float flBehind = max( 0, Depth::Linearize( vHit.z, vHit.xy ) - flSurfaceDepth );
					// A single depth layer only stands for the visible surface within the thickness bound
					float flThickness = clamp( flSurfaceDepth * 0.04, 6, 20 );
					if ( flBehind >= flThickness )
					{
						// Behind something of unknown depth: the screen can't say what the ray meets from here
						result.Distance = RC_WORLD_DISTANCE( flHitT );
						return result;
					}

					// Rasterized depth can overlap a ray leaving its own surface: only a surface that faces the ray stops it
					float3 vHitWs = Depth::GetWorldPosition( float2( vCell ) + 0.5 );
					if ( dot( RcNormal( vCell, vHitWs ), vDirectionWs ) < 0 )
					{
						result.Kind = RC_TRACE_HIT;
						result.Distance = RC_WORLD_DISTANCE( flHitT );
						result.Pixel = vHit.xy;
						return result;
					}
				}
			}

			t = flExit + 0.001;
			nMip = min( nMip + 1, int( nLevels ) - 1 );
		}

		// Out of steps: clear this far
		result.Distance = RC_WORLD_DISTANCE( t );
		return result;
	}

	// One ray can only deposit so much (RC_RADIANCE_MAX).
	float3 RcLimitRadiance( float3 vColor )
	{
		return vColor * min( 1.0, RC_RADIANCE_MAX / max( max( vColor.r, max( vColor.g, vColor.b ) ), 1e-6 ) );
	}

	bool RcSampleHistory( float2 vLastPixel, out float3 vRadiance )
	{
		vRadiance = 0;
		float2 vLastUv = vLastPixel * g_vInvViewportSize;
		if ( !all( vLastUv >= 0 ) || !all( vLastUv < 1 ) )
			return false;

		uint nWidth, nHeight;
		g_tRcHistory.GetDimensions( nWidth, nHeight );
		float3 vColor = g_tRcHistory.SampleLevel( g_sBilinearClamp, ( vLastPixel + g_vViewportOffset ) / float2( nWidth, nHeight ), 0 ).rgb;

		// Overbright history is Inf in half float.
		vColor = select( isnan( vColor ), 0.0f, clamp( vColor, 0.0f, 65504.0f ) );
		vRadiance = RcLimitRadiance( vColor );
		return true;
	}

	// The radiance a ray ends on, from the last lit frame: where its hit was then, or where its direction was for the sky.
	// False where that frame doesn't show it.
	bool RcRadiance( RcTrace trace, float3 vDirectionWs, out float3 vRadiance )
	{
		vRadiance = 0;
		if ( g_Rc.Limits.w == 0 )
			return false;

		float2 vLastPixel;
		if ( trace.Kind == RC_TRACE_SKY )
		{
			float4 vLastPs = mul( g_matCurrFrameViewToPrevFrameProj, float4( Vector3WsToVs( vDirectionWs ), 0.0 ) );
			if ( vLastPs.w <= 0 )
				return false;
			vLastPixel = vLastPs.xy / vLastPs.w;
		}
		else
		{
			// Reproject the surface under the hit pixel rather than the ray's own depth
			float3 vLastSs = Motion::Get( floor( trace.Pixel ) + 0.5 );
			if ( !( vLastSs.z >= 0 && vLastSs.z < 1 ) )
				return false;
			vLastPixel = vLastSs.xy;
		}

		return RcSampleHistory( vLastPixel, vRadiance );
	}

	#if D_TRACE_BACKEND != 0
		// Light packed as RGB9E5: nine bits each of red, green and blue under a shared exponent (TraceSurface.PackHdr)
		float3 RcUnpackHdr( uint nPacked )
		{
			float flStep = exp2( float( int( nPacked >> 27 ) ) - 24.0 );
			return float3( nPacked & 511u, ( nPacked >> 9 ) & 511u, ( nPacked >> 18 ) & 511u ) * flStep;
		}

		// What a hit triangle sends back along the ray: its albedo under the light that reaches it, and the light it gives off
		float3 RcLitAlbedo( uint2 vSurface, float3 vLight )
		{
			uint nColour = vSurface.x;
			float3 vAlbedo = float3( nColour & 255u, ( nColour >> 8 ) & 255u, ( nColour >> 16 ) & 255u ) * ( 1.0 / 255.0 );
			return RcLimitRadiance( max( vAlbedo * vLight + RcUnpackHdr( vSurface.y ), 0.0 ) );
		}
	#endif

	#if D_TRACE_BACKEND == TRACE_SOFTWARE
		// Carry on through the scene's static geometry where the screen stopped knowing (the paper's rays are all traced
		// against the scene). What the ray hits is lit by the sun, if nothing static is in the sun's way, and the ambient
		// light, and adds the light it gives off itself: one bounce, of those lights only. A ray that hits nothing has left the scene: every cascade but the
		// last learns it is clear, and the last learns nothing, which leaves the sky to the surface's own ambient light.
		void RcSceneTrace( float3 vOriginWs, float3 vDirectionWs, inout RcTrace trace, inout float3 vRadiance )
		{
			// From a little before where the screen lost it, so a surface the screen stopped at isn't started behind
			float flStart = max( trace.Distance - max( 1.0, trace.Distance * 0.02 ), 0.0 );
			float flReach = g_Rc.Sun.w;
			if ( flStart >= flReach )
				return;

			Bvh::Hit hit;
			if ( !Bvh::Trace( vOriginWs + vDirectionWs * flStart, vDirectionWs, flReach - flStart, hit ) )
			{
				trace.Distance = 1e29;
				return;
			}

			float3 vHitNormal = dot( hit.Normal, vDirectionWs ) > 0 ? -hit.Normal : hit.Normal;
			float3 vHitWs = vOriginWs + vDirectionWs * ( flStart + hit.Distance ) + vHitNormal * RC_RAY_BIAS;

			float3 vLight = g_Rc.Ambient.rgb;
			float flSun = dot( vHitNormal, g_Rc.Sun.xyz );
			if ( flSun > 0 && any( g_Rc.SunColor.rgb > 0 ) && !Bvh::Occluded( vHitWs, g_Rc.Sun.xyz, flReach ) )
				vLight += g_Rc.SunColor.rgb * flSun;

			trace.Kind = RC_TRACE_HIT;
			trace.Distance = flStart + hit.Distance;
			vRadiance = RcLitAlbedo( g_RcTriangleColours[hit.Id], vLight );
		}
	#elif D_TRACE_BACKEND == TRACE_RAY_QUERY
		RayDesc RcRayDesc( float3 vOriginWs, float3 vDirectionWs )
		{
			RayDesc ray;
			ray.Origin = vOriginWs;
			ray.Direction = vDirectionWs;
			ray.TMin = 0;
			ray.TMax = g_Rc.Sun.w;
			return ray;
		}

		bool RcRayQueryOccluded( float3 vOriginWs, float3 vDirectionWs )
		{
			RayQuery<RAY_FLAG_FORCE_OPAQUE | RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> query;
			query.TraceRayInline( g_RcRayTracingScene, 0, 0xff, RcRayDesc( vOriginWs, vDirectionWs ) );
			while ( query.Proceed() ) {}
			return query.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
		}

		// History at the projected hit is valid only if the corresponding current depth is the visible surface.
		bool RcVisibleHit( float3 vPositionWs, out float2 vPixel )
		{
			vPixel = 0;
			float4 vClip = Position4WsToPs( float4( vPositionWs, 1 ) );
			if ( vClip.w <= 0 || vClip.z <= 0 || vClip.z >= vClip.w )
				return false;

			float3 vNdc = vClip.xyz / vClip.w;
			vPixel = ( vNdc.xy * float2( 0.5, -0.5 ) + 0.5 ) * g_vViewportSize;
			if ( !all( vPixel >= 0 ) || !all( vPixel < g_vViewportSize ) )
				return false;

			float flDepth = Depth::Normalize( g_tDepthChain.Load( int3( vPixel, 0 ) ).y );
			if ( flDepth <= 0 )
				return false;

			float flViewDepth = Depth::Linearize( flDepth, vPixel );
			float flHitDepth = Depth::Linearize( vNdc.z, vPixel );
			return abs( flViewDepth - flHitDepth ) <= max( 2.0 * RC_RAY_BIAS, flViewDepth * 0.002 );
		}

		RcTrace RcRayQueryTrace( float3 vOriginWs, float3 vDirectionWs, float flIntervalStart, out float3 vRadiance )
		{
			vRadiance = 0;
			RayQuery<RAY_FLAG_FORCE_OPAQUE> query;
			query.TraceRayInline( g_RcRayTracingScene, 0, 0xff, RcRayDesc( vOriginWs, vDirectionWs ) );
			while ( query.Proceed() ) {}

			if ( query.CommittedStatus() != COMMITTED_TRIANGLE_HIT )
			{
				RcTrace screen = RcScreenTrace( vOriginWs, vDirectionWs );
				if ( screen.Kind == RC_TRACE_UNKNOWN )
					screen.Distance = 1e29;
				else if ( !RcRadiance( screen, vDirectionWs, vRadiance ) )
					screen.Kind = RC_TRACE_UNKNOWN;
				return screen;
			}

			RcTrace trace;
			trace.Kind = RC_TRACE_HIT;
			trace.Distance = query.CommittedRayT();
			trace.Pixel = 0;
			if ( trace.Distance < flIntervalStart )
				return trace;

			// The scene is static. A nearer visible object can stop its ray, but a screen march can't shade a hidden hit.
			uint nPrimitive = query.CommittedPrimitiveIndex();
			float3 vHitWs = vOriginWs + vDirectionWs * trace.Distance;
			if ( g_Rc.Limits.w != 0 )
			{
				float flCloser = max( trace.Distance - RC_RAY_BIAS, 0 );
				RcTrace screen = RcScreenTrace( vOriginWs, vDirectionWs, flCloser );
				if ( screen.Kind == RC_TRACE_HIT && screen.Distance < flCloser
					&& RcVisibleHit( vOriginWs + vDirectionWs * screen.Distance, screen.Pixel )
					&& RcRadiance( screen, vDirectionWs, vRadiance ) )
					return screen;

				if ( RcVisibleHit( vHitWs, trace.Pixel ) )
				{
					float3 vLastSs = Motion::GetFromWorldPosition( vHitWs );
					if ( vLastSs.z >= 0 && vLastSs.z < 1 && RcSampleHistory( vLastSs.xy, vRadiance ) )
						return trace;
				}
			}

			float3 vNormal = g_RcRayTracingNormals[nPrimitive].xyz;
			float3 vHitNormal = dot( vNormal, vDirectionWs ) > 0 ? -vNormal : vNormal;
			float3 vLight = g_Rc.Ambient.rgb;
			float flSun = dot( vHitNormal, g_Rc.Sun.xyz );
			if ( flSun > 0 && any( g_Rc.SunColor.rgb > 0 ) && !RcRayQueryOccluded( vHitWs + vHitNormal * RC_RAY_BIAS, g_Rc.Sun.xyz ) )
				vLight += g_Rc.SunColor.rgb * flSun;

			vRadiance = RcLitAlbedo( g_RcRayTracingColors[nPrimitive], vLight );
			return trace;
		}
	#endif

	[numthreads( 8, 8, 1 )]
	[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
	{
		if ( any( vThreadId.xy >= uint2( g_Rc.Size.zw ) ) )
			return;

		float3 vPositionWs, vNormalWs;
		uint nLod, nKey;
		if ( !RcRayProbe( vThreadId.xy, vPositionWs, vNormalWs, nLod, nKey ) )
			return;

		uint nProbe = RcFind( 0u, nKey );
		if ( nProbe == RC_NONE )
			return;

		// The probe's next term of the sequence, jittered as a whole each frame, and flipped to leave the surface
		// (algorithm 3, lines 24 to 27)
		uint nSequence;
		g_RcProbes.InterlockedAdd( RcProbeAt( 0u, nProbe ) + RC_PROBE_OFFSET, 1u, nSequence );
		float2 vUv = frac( RcR2( nSequence ) + g_Rc.Jitter.xy );
		float3 vDirectionWs = RcDecodeDir( vUv );
		if ( dot( vDirectionWs, vNormalWs ) < 0 )
		{
			vDirectionWs = -vDirectionWs;
			vUv = RcEncodeDir( vDirectionWs );
		}

		float3 vOriginWs = vPositionWs + vNormalWs * RC_RAY_BIAS;
		float flIntervalStart = RcIntervalStart( nLod );
		float3 vRadiance = 0;
		#if D_TRACE_BACKEND == TRACE_RAY_QUERY
			RcTrace trace = RcRayQueryTrace( vOriginWs, vDirectionWs, flIntervalStart, vRadiance );
		#else
			RcTrace trace = RcScreenTrace( vOriginWs, vDirectionWs );
			if ( trace.Kind != RC_TRACE_UNKNOWN && !RcRadiance( trace, vDirectionWs, vRadiance ) )
				trace.Kind = RC_TRACE_UNKNOWN;

			#if D_TRACE_BACKEND == TRACE_SOFTWARE
				if ( trace.Kind == RC_TRACE_UNKNOWN )
					RcSceneTrace( vOriginWs, vDirectionWs, trace, vRadiance );
			#endif
		#endif

		// Nearer than cascade 0 starts: cascade -1's to find, at every pixel (section 7.1)
		if ( trace.Distance < flIntervalStart )
			return;

		// Split the ray (section 5): every cascade whose interval it crossed learns that it is clear there, the one it
		// ended in takes its radiance, and the ones above learn nothing. Each deposit goes to the probe nearest the ray's
		// origin and the direction nearest the ray's.
		uint3 vFixed = uint3( vRadiance * RC_RADIANCE_SCALE + 0.5 );
		for ( uint nCascade = 0; nCascade < RC_CASCADES && nProbe != RC_NONE; nCascade++ )
		{
			uint nAt = RcAccumAt( nCascade, nProbe, RcDirIndex( vUv, nCascade ) );
			bool bThrough = trace.Distance > RcIntervalEnd( nCascade, nLod );

			// A direction that has its fill this frame takes no more, so the sums stay in range
			uint nOld;
			if ( ( g_RcAccum.Load( nAt + 12u ) & 0xffffu ) < (uint)g_Rc.Limits.y )
			{
				if ( bThrough )
				{
					g_RcAccum.InterlockedAdd( nAt + 12u, 0x10001u, nOld );
				}
				else if ( trace.Kind != RC_TRACE_UNKNOWN )
				{
					g_RcAccum.InterlockedAdd( nAt, vFixed.r, nOld );
					g_RcAccum.InterlockedAdd( nAt + 4u, vFixed.g, nOld );
					g_RcAccum.InterlockedAdd( nAt + 8u, vFixed.b, nOld );
					g_RcAccum.InterlockedAdd( nAt + 12u, 1u, nOld );
				}
			}

			if ( !bThrough )
				break;

			nProbe = g_RcProbes.Load( RcProbeAt( nCascade, nProbe ) + RC_PROBE_PARENTS );
		}
	}

#elif D_PASS == PASS_MERGE

	// The cascade above's cones around a probe, in a direction of the probe's own cascade: what that cascade keeps is
	// already averaged over the four of its directions that merge into this one
	float4 RcInterpolateUp( uint nCascade, uint vParents[8], uint nDir )
	{
		float4 vSum = 0;
		float flWeight = 0;
		for ( uint i = 0; i < 8u; i++ )
		{
			if ( vParents[i] == RC_NONE )
				continue;

			float4 vCone = RcLoadMerged( RcMergedAt( nCascade + 1u, vParents[i], nDir ) );
			if ( vCone.a < 0 )
				continue;

			float w = RcParentWeight( i );
			vSum += vCone * w;
			flWeight += w;
		}

		return flWeight > 0 ? vSum / flWeight : 0;
	}

	[numthreads( 64, 1, 1 )]
	[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
	{
		uint nCascade = RcCascade();
		uint nMergedDirs = RcMergedDirs( nCascade );
		uint nIndex = RcLinear( vThreadId );
		uint nProbe = nIndex / nMergedDirs;
		uint nMerged = nIndex % nMergedDirs;
		if ( nProbe >= RcPool( nCascade ) )
			return;

		uint nProbeAt = RcProbeAt( nCascade, nProbe );
		if ( !RcUsedThisFrame( nProbeAt ) )
			return;

		bool bTop = nCascade + 1u >= RC_CASCADES;
		uint vParents[8];
		for ( uint p = 0; p < 8u; p++ )
			vParents[p] = bTop ? RC_NONE : g_RcProbes.Load( nProbeAt + RC_PROBE_PARENTS + p * 4u );

		float flHistory = float( max( g_Rc.Limits.x, 1 ) );
		uint nChildren = nCascade == 0u ? 1u : 4u;
		float4 vSum = 0;
		float flValid = 0;
		for ( uint i = 0; i < nChildren; i++ )
		{
			uint nDir = nCascade == 0u ? nMerged : nMerged * 4u + i;
			uint nAt = RcAccumAt( nCascade, nProbe, nDir );
			uint nCounts = g_RcAccum.Load( nAt + 12u );
			float flRays = float( nCounts & 0xffffu );

			// No ray gave this direction anything: it isn't read (section 5)
			if ( flRays <= 0 )
				continue;

			float flThrough = float( nCounts >> 16 );
			float3 vDeposited = float3( g_RcAccum.Load( nAt ), g_RcAccum.Load( nAt + 4u ), g_RcAccum.Load( nAt + 8u ) );

			// Temporal accumulation (section 5.2): the deposits stay from frame to frame, scaled down to so many rays'
			// worth so newer ones count for more
			if ( flRays > flHistory )
			{
				float flScale = flHistory / flRays;
				vDeposited = floor( vDeposited * flScale + 0.5 );
				flThrough = min( floor( flThrough * flScale + 0.5 ), flHistory );
				flRays = flHistory;
				g_RcAccum.Store( nAt, (uint)vDeposited.r );
				g_RcAccum.Store( nAt + 4u, (uint)vDeposited.g );
				g_RcAccum.Store( nAt + 8u, (uint)vDeposited.b );
				g_RcAccum.Store( nAt + 12u, (uint)flRays | ( (uint)flThrough << 16 ) );
			}

			// The interval's radiance and transmittance, then what the cascade above sees through it (equation 7). Alpha
			// is how much of the cone is accounted for: the rays that hit, and as much of the rest as the cascade above has
			float3 vRadiance = vDeposited / ( flRays * RC_RADIANCE_SCALE );
			float flTransmittance = flThrough / flRays;
			float4 vAbove = 0;
			if ( !bTop && flTransmittance > 0 )
				vAbove = RcInterpolateUp( nCascade, vParents, nDir );

			vSum += float4( vRadiance + flTransmittance * vAbove.rgb, 1.0 - flTransmittance + flTransmittance * vAbove.a );
			flValid += 1.0;
		}

		RcStoreMerged( RcMergedAt( nCascade, nProbe, nMerged ), flValid > 0 ? vSum / flValid : float4( 0, 0, 0, -1 ) );
	}

#elif D_PASS == PASS_IRRADIANCE

	[numthreads( 64, 1, 1 )]
	[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
	{
		uint nTexels = RC_ATLAS_TILE * RC_ATLAS_TILE;
		uint nIndex = RcLinear( vThreadId );
		uint nProbe = nIndex / nTexels;
		uint2 vTexel = uint2( nIndex % RC_ATLAS_TILE, ( nIndex % nTexels ) / RC_ATLAS_TILE );
		if ( nProbe >= RcPool( 0u ) || !RcUsedThisFrame( RcProbeAt( 0u, nProbe ) ) )
			return;

		// The border's texels are the map's across its edges, so a bilinear tap never leaves the tile
		float3 vNormal = RcOctDecode( RcOctWrap( ( float2( vTexel ) - 0.5 ) / RC_ATLAS_INNER ) );

		// The rendering equation for a Lambertian surface over the cones, as the radiance the surface would see were the
		// whole hemisphere what the cones average: irradiance over pi. Directions no ray filled leave the rest to stand for
		// them; with few filled, less of the result is claimed.
		float4 vSum = 0;
		float flFilled = 0, flAll = 0;
		for ( uint i = 0; i < RC_BASE_DIRS; i++ )
		{
			float w = dot( vNormal, RcIndexDir( i, 0u ) );
			if ( w <= 0 )
				continue;

			flAll += w;
			float4 vCone = RcLoadMerged( RcMergedAt( 0u, nProbe, i ) );
			if ( vCone.a < 0 )
				continue;

			vSum += vCone * w;
			flFilled += w;
		}

		float4 vIrradiance = 0;
		if ( flFilled > 0 )
			vIrradiance = vSum / flFilled * saturate( flFilled / ( 0.5 * flAll ) );

		g_RcAtlasOut[ RcAtlasTile( nProbe ) + vTexel ] = vIrradiance;
	}

#elif D_PASS == PASS_RESOLVE

	#define RC_NEAR_DIRECTIONS 6
	#define RC_NEAR_STEPS 4

	// The irradiance at a surface from one LOD's cascade 0 probes: those that exist of the eight around it, each sampled
	// towards the normal, by their trilinear weights
	float4 RcGather( float3 vPositionWs, float3 vNormalWs, uint nLod, float2 vAtlasSize, out float flWeight )
	{
		float3 vGrid = vPositionWs / RcSpacing( 0u, nLod ) - 0.5;
		float3 vBase = floor( vGrid );
		float3 vFraction = vGrid - vBase;
		float2 vOct = RcOctEncode( vNormalWs ) * RC_ATLAS_INNER + 1.0;

		float4 vSum = 0;
		flWeight = 0;
		for ( uint i = 0; i < 8u; i++ )
		{
			int3 vCorner = int3( i & 1u, ( i >> 1 ) & 1u, ( i >> 2 ) & 1u );
			float3 vAxis = lerp( 1.0 - vFraction, vFraction, float3( vCorner ) );
			float w = vAxis.x * vAxis.y * vAxis.z;
			if ( w <= 1e-4 )
				continue;

			uint nProbe = RcFind( 0u, RcMakeKey( int3( vBase ) + vCorner, 0u, nLod ) );
			if ( nProbe == RC_NONE )
				continue;

			vSum += g_tRcAtlas.SampleLevel( g_sBilinearClamp, ( float2( RcAtlasTile( nProbe ) ) + vOct ) / vAtlasSize, 0 ) * w;
			flWeight += w;
		}

		return flWeight > 0 ? vSum / flWeight : 0;
	}

	float RcGradientNoise( float2 vPixel ) { return frac( 52.9829189 * frac( dot( vPixel, float2( 0.06711056, 0.00583715 ) ) ) ); }

	// Cascade -1: how much of the hemisphere within reach of a surface is clear, from short marches against depth. The
	// cascades' rays skip what's this near (PASS_TRACE), so features finer than their probes are found here. The paper's
	// cheaper form: an ambient term over the irradiance, not radiance of its own.
	float RcNearVisibility( int2 vPixel, float3 vPositionWs, float3 vNormalWs, uint nLod )
	{
		float flReach = RcIntervalStart( nLod );
		if ( flReach <= 0 )
			return 1.0;

		float3 vTangent = normalize( abs( vNormalWs.z ) < 0.99 ? cross( vNormalWs, float3( 0, 0, 1 ) ) : cross( vNormalWs, float3( 1, 0, 0 ) ) );
		float3 vBitangent = cross( vNormalWs, vTangent );
		float flTurn = RcGradientNoise( float2( vPixel ) ) * 6.28318530718;

		float flOccluded = 0;
		for ( int i = 0; i < RC_NEAR_DIRECTIONS; i++ )
		{
			// Cosine-weighted, so every direction counts the same
			float r = sqrt( ( i + 0.5 ) / RC_NEAR_DIRECTIONS );
			float flPhi = flTurn + i * 2.39996323;
			float3 vDirection = ( vTangent * cos( flPhi ) + vBitangent * sin( flPhi ) ) * r + vNormalWs * sqrt( 1.0 - r * r );

			for ( int s = 0; s < RC_NEAR_STEPS; s++ )
			{
				float3 vSample = vPositionWs + vDirection * ( flReach * ( s + 0.5 ) / RC_NEAR_STEPS );
				float4 vClip = Position4WsToPs( float4( vSample, 1 ) );
				if ( vClip.w <= 0 )
					break;

				float3 vNdc = vClip.xyz / vClip.w;
				float2 vAt = ( vNdc.xy * float2( 0.5, -0.5 ) + 0.5 ) * g_vViewportSize;
				if ( any( vAt < 0 ) || any( vAt >= g_vViewportSize ) || vNdc.z <= 0 || vNdc.z >= 1 )
					break;

				// Reverse Z: a greater depth is nearer. Occluded by what's in front of the sample, unless it's so far in
				// front that the sample is likely just behind it
				float flScene = Depth::GetNormalized( vAt );
				if ( flScene <= vNdc.z )
					continue;

				float flBehind = Depth::Linearize( vNdc.z, vAt ) - Depth::Linearize( flScene, vAt );
				if ( flBehind > 0.05 * flReach && flBehind < 2.0 * flReach )
				{
					flOccluded += 1.0;
					break;
				}
			}
		}

		return 1.0 - flOccluded / RC_NEAR_DIRECTIONS;
	}

	[numthreads( 8, 8, 1 )]
	[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID )
	{
		int2 vPixel = int2( vThreadId.xy );
		if ( any( vPixel >= g_Rc.Size.xy ) )
			return;

		float3 vPositionWs, vNormalWs;
		if ( !RcSurface( vPixel, vPositionWs, vNormalWs ) )
		{
			g_RcOut[ vPixel ] = 0;
			return;
		}

		uint nWidth, nHeight;
		g_tRcAtlas.GetDimensions( nWidth, nHeight );
		float2 vAtlasSize = float2( nWidth, nHeight );

		// One LOD's probes, or across the overlap of two a blend of both (section 4.1); where only one has probes, that one
		uint nLod;
		float flBlend;
		RcSelectLod( vPositionWs, nLod, flBlend );
		float flNear, flFar = 0;
		float4 vResult = RcGather( vPositionWs, vNormalWs, nLod, vAtlasSize, flNear );
		if ( flBlend > 0 || flNear <= 0 )
		{
			float4 vNext = RcGather( vPositionWs, vNormalWs, nLod + 1u, vAtlasSize, flFar );
			if ( flFar > 0 )
				vResult = flNear > 0 ? lerp( vResult, vNext, flBlend ) : vNext;
		}

		vResult = float4( max( vResult.rgb, 0 ), saturate( vResult.a ) );

		// What's near blocks that much of the hemisphere and gives no light of its own: resolved, and dark
		float flVisibility = RcNearVisibility( vPixel, vPositionWs, vNormalWs, nLod );
		vResult = float4( vResult.rgb * flVisibility, 1.0 - flVisibility * ( 1.0 - vResult.a ) );

		// Debug views (GlobalIlluminationSettings.Debug), as the surface's whole indirect light
		if ( g_Rc.Limits.z == 1 )
		{
			// How much the cascades resolved
			vResult = float4( vResult.aaa, 1 );
		}
		else if ( g_Rc.Limits.z == 2 )
		{
			// The cascade 0 probe nearest each pixel: black where it has none
			uint nProbe = RcFind( 0u, RcMakeKey( RcCell( vPositionWs, 0u, nLod ), 0u, nLod ) );
			uint nColor = RcHashKey( nProbe );
			vResult = float4( nProbe == RC_NONE ? float3( 0, 0, 0 ) : float3( nColor & 255u, ( nColor >> 8 ) & 255u, ( nColor >> 16 ) & 255u ) / 255.0, 1 );
		}
		else if ( g_Rc.Limits.z == 3 )
		{
			// The LOD, and the overlap with the next in blue
			vResult = float4( frac( nLod * 0.381966 ), frac( nLod * 0.618034 + 0.25 ), flBlend, 1 );
		}
		else
		{
			// Scale the resolved light and leave its coverage of the surface's ambient light intact.
			vResult.rgb = min( vResult.rgb * g_flRcIntensity, 65504.0f );
		}

		g_RcOut[ vPixel ] = vResult;
	}

#endif
