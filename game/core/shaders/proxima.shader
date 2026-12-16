// Proxima GGX: a surface with its own direct lighting. Every light the engine's light loops shade the pixel with goes
// through Light (dual-lobe or anisotropic GGX, diffuse fresnel and retroreflection, a smoothed terminator, fast
// subsurface transmission, a cornea lobe for eyes); the engine keeps the indirect light (probes, lightmaps, GI, cubemaps
// and screen-space reflections), decals, fog and the passes. Eyes get a parallax iris, shells a dithered fur cut, and
// alpha a stable 8x8 Bayer dither instead of alpha to coverage.
import sbox.surface.v1;

/// The mesh's own position for the shell noise: object space, so the fur stays on a moving, skinned mesh.
public struct ProximaVaryings
{
	public float3 ObjectPosition;
}

// The 8x8 ordered dither's thresholds, 0..63
static const float kProximaBayer[64] = {
	0, 32, 8, 40, 2, 34, 10, 42,
	48, 16, 56, 24, 50, 18, 58, 26,
	12, 44, 4, 36, 14, 46, 6, 38,
	60, 28, 52, 20, 62, 30, 54, 22,
	3, 35, 11, 43, 1, 33, 9, 41,
	51, 19, 59, 27, 49, 17, 57, 25,
	15, 47, 7, 39, 13, 45, 5, 37,
	63, 31, 55, 23, 61, 29, 53, 21
};

// Past these view distances the eye's iris, the shells and transmission switch off (the shells drop every layer above
// the base, rather than drawing them solid)
static const float kProximaEyeDistance = 512;
static const float kProximaShellDistance = 512;
static const float kProximaSssDistance = 1024;

public struct Proxima : ISurface
{
	typealias Varyings = ProximaVaryings;

	// --- Rendering ---
	[Group( "Rendering", 1, 10 ), Feature, AlphaTest] bool UseAlphaTest;
	// Off leaves UseAlphaTest's alpha test as it is: a second [AlphaTest] bool would turn it off, the last field's state being the one kept
	[Group( "Rendering", 1, 20 ), Feature, Range( 0, 1 ), AlphaTestMap( true )] int UseShell;
	[Group( "Rendering", 1, 30 ), Specialize] bool UseEye;
	// 0: Lambert and one GGX lobe. 1: Proxima without retroreflection or transmission. 2: everything
	[Group( "Rendering", 1, 40 ), Options( "Low | Medium | High" ), Range( 0, 2 ), Specialize] int Quality = 2;

	// --- Color ---
	// Its alpha is the material's translucency map, packed there by the name's convention
	[Group( "Color", 10, 10 ), Srgb] Texture2D Color;
	[Group( "Color", 10, 20 ), Color] float3 ColorTint = float3( 1, 1, 1 );
	[Group( "Texture Coordinates", 11, 10 )] float2 UvScale = float2( 1, 1 );
	[Group( "Texture Coordinates", 11, 20 )] float2 UvOffset;

	// --- Normal ---
	[Group( "Normal", 20, 10 )] Texture2D Normal;
	[Group( "Normal", 20, 20 ), Range( -4, 4 )] float NormalScale = 1;
	// The old shader flipped green twice (by hand, then again in TransformNormal): maps made for it need this on
	[Group( "Normal", 20, 30 )] bool FlipNormalGreen;

	// --- Metalness, roughness, specular (r, g, b of one map) ---
	[Group( "Specular", 30, 10 ), Input( Inputs.Ors, "Specular", 30, 10 ), Suffix( Inputs.Ors, "_ors" ), InputDefault( Inputs.Ors, 1.0, 1.0, 1.0 ),
		Channel( Mask.RGB, Inputs.Ors )] Texture2D Ors;
	[Group( "Specular", 30, 20 ), Range( 0, 1 )] float Metalness = 0;
	[Group( "Specular", 30, 30 ), Range( 0, 1 )] float Roughness = 1;
	[Group( "Specular", 30, 40 ), Range( 0, 1 )] float Specular = 0.5;
	[Group( "Specular", 30, 50 ), Range( 0, 1 )] float SpecularFresnelFalloff = 0.5;
	// A second, sharper GGX lobe: how much of it, and its roughness as a factor of the first's
	[Group( "Specular", 30, 60 ), Range( 0, 1 )] float LobeMix = 0.5;
	[Group( "Specular", 30, 70 ), Range( 0, 1 )] float LobeRoughnessScale = 0.5;
	// The engine's cubemap and screen-space reflections (the old shader had none)
	[Group( "Specular", 30, 80 )] bool Reflections = true;

	// --- Ambient occlusion ---
	[Group( "Ambient Occlusion", 40, 10 ), Input( Inputs.AmbientOcclusion, "Ambient Occlusion", 40, 10 ), Channel( Mask.R, Inputs.AmbientOcclusion )] Texture2D AmbientOcclusion;
	[Group( "Ambient Occlusion", 40, 20 ), Range( 0, 10 )] float AmbientOcclusionStrength = 1;

	// --- Emission ---
	[Group( "Emission", 50, 10 ), Srgb, Input( Inputs.Emission, "Emission", 50, 10 ), Suffix( Inputs.Emission, "_emission" ), InputDefault( Inputs.Emission, 0.0, 0.0, 0.0 ),
		InputSpace( Inputs.Emission, ColorSpace.Srgb ), Channel( Mask.RGB, Inputs.Emission )] Texture2D Emission;
	[Group( "Emission", 50, 20 ), Range( 0, 256 )] float EmissionStrength = 0;

	// --- Diffuse ---
	[Group( "Diffuse", 60, 10 ), Range( 0, 1 )] float Rho = 1;
	[Group( "Diffuse", 60, 20 ), Range( -1, 1 )] float SmoothTerminator = 0;
	[Group( "Diffuse", 60, 30 ), Range( 0, 1 )] float SmoothTerminatorLength = 0.5;
	[Group( "Diffuse", 60, 40 ), Color] float3 DiffuseFresnelTint = float3( 1, 1, 1 );
	[Group( "Diffuse", 60, 50 ), Range( 0, 256 )] float DiffuseFresnel = 1;
	[Group( "Diffuse", 60, 60 ), Range( 0, 1 )] float DiffuseFresnelFalloff = 0.75;
	[Group( "Diffuse", 60, 70 ), Range( 0, 1 )] float DiffuseFresnelTangentFalloff = 0.75;
	[Group( "Diffuse", 60, 80 ), Color] float3 RetroreflectionTint = float3( 1, 1, 1 );
	[Group( "Diffuse", 60, 90 ), Range( 0, 256 )] float Retroreflection = 1;
	[Group( "Diffuse", 60, 100 ), Range( 0, 1 )] float RetroreflectionFalloff = 0.75;
	[Group( "Diffuse", 60, 110 ), Range( 0, 1 )] float RetroreflectionTangentFalloff = 0.75;

	// --- Subsurface transmission ---
	[Group( "Subsurface", 70, 10 ), Input( Inputs.Thickness, "Subsurface", 70, 10 ), Suffix( Inputs.Thickness, "_thickness" ), InputDefault( Inputs.Thickness, 1.0, 1.0, 1.0 ),
		Channel( Mask.R, Inputs.Thickness )] Texture2D Thickness;
	[Group( "Subsurface", 70, 20 ), Color] float3 ThicknessColor = float3( 1, 1, 1 );
	[Group( "Subsurface", 70, 30 ), Range( 0, 10 )] float SssDistortion = 0.5;
	[Group( "Subsurface", 70, 40 ), Range( 0, 10 )] float SssPower = 0.5;
	[Group( "Subsurface", 70, 50 ), Range( 0, 10 )] float SssScale = 0;
	[Group( "Subsurface", 70, 60 ), Range( 0, 10 )] float SssAmbient = 0;
	// How far the light's shadow blocks transmission: 0 lets back light through thin parts, 1 stops it leaking through walls
	[Group( "Subsurface", 70, 70 ), Range( 0, 1 )] float SssShadowing = 0;

	// --- Hair: anisotropic specular along the tangent, or along a flow map's direction where one is set ---
	[Group( "Hair", 80, 10 ), Range( -1, 1 )] float Anisotropy = 0;
	[Group( "Hair", 80, 20 ), Input( Inputs.Flow, "Hair", 80, 20 ), Suffix( Inputs.Flow, "_flow" ), InputDefault( Inputs.Flow, 0.5, 0.5, 1.0 ),
		Channel( Mask.RG, Inputs.Flow )] Texture2D Flow;

	// --- Eyes ---
	[Group( "Eyes", 90, 10 ), ShowIf( "UseEye != 0" ), Srgb, Input( Inputs.Iris, "Eyes", 90, 10 ), Suffix( Inputs.Iris, "_iris" ), InputDefault( Inputs.Iris, 1.0, 1.0, 1.0 ),
		InputSpace( Inputs.Iris, ColorSpace.Srgb ), Channel( Mask.RGB, Inputs.Iris )] Texture2D Iris;
	[Group( "Eyes", 90, 20 ), ShowIf( "UseEye != 0" ), Range( 0, 10 )] float CorneaIntensity = 0.05;
	[Group( "Eyes", 90, 30 ), ShowIf( "UseEye != 0" ), Range( 0, 0.2 )] float IrisDepth = 0.05;
	[Group( "Eyes", 90, 40 ), ShowIf( "UseEye != 0" ), Range( 0.5, 1.5 )] float IrisScale = 1;
	[Group( "Eyes", 90, 50 ), ShowIf( "UseEye != 0" ), Range( 0, 1 )] float LimbusDarkening = 0.5;

	// --- Shells: this material's layer (0 base .. 1 tip), the fur's noise and how it combs downward ---
	[Group( "Shell", 100, 10 ), ShowIf( "UseShell != 0" ), Range( 0, 1 )] float ShellLayer = 0.5;
	[Group( "Shell", 100, 20 ), ShowIf( "UseShell != 0" ), Range( 0, 1000 )] float NoiseFrequency = 0.8;
	[Group( "Shell", 100, 30 ), ShowIf( "UseShell != 0" ), Range( 1, 8 )] float NoiseOctaves = 1;
	[Group( "Shell", 100, 40 ), ShowIf( "UseShell != 0" ), Range( 0, 5 )] float BeardDownBias = 1.8;

	// -------------------------------------------------------------------------------------------------------------------

	public void Vertex( inout WorldVertexInput v, inout Varyings values )
	{
		values.ObjectPosition = v.ObjectPosition;
	}

	/// A material texture at the scaled uv with its gradients, so it reads the right mip in the light loop too.
	float4 Tex( SurfaceInput<Varyings> i, MaterialTexture2D texture, float2 uv )
	{
		return i.SampleGrad( texture, uv, i.UvDdx * UvScale, i.UvDdy * UvScale );
	}

	float2 MaterialUv( SurfaceInput<Varyings> i )
	{
		return i.Uv * UvScale + UvOffset;
	}

	/// The ordered dither's threshold at a pixel, centred in its step: 0 keeps nothing, 1 everything.
	static float Bayer( float2 pixel )
	{
		uint2 p = uint2( pixel ) & 7;
		return ( kProximaBayer[p.y * 8 + p.x] + 0.5 ) / 64.0;
	}

	static float Hash( float3 p )
	{
		p = frac( p * 0.3183099 + 0.1 );
		p *= 17.0;
		return frac( p.x * p.y * p.z * ( p.x + p.y + p.z ) );
	}

	/// Trilinear value noise, 0..1.
	static float ValueNoise( float3 x )
	{
		float3 c = floor( x );
		float3 f = frac( x );
		f = f * f * ( 3.0 - 2.0 * f );
		return lerp(
			lerp( lerp( Hash( c ), Hash( c + float3( 1, 0, 0 ) ), f.x ), lerp( Hash( c + float3( 0, 1, 0 ) ), Hash( c + float3( 1, 1, 0 ) ), f.x ), f.y ),
			lerp( lerp( Hash( c + float3( 0, 0, 1 ) ), Hash( c + float3( 1, 0, 1 ) ), f.x ), lerp( Hash( c + float3( 0, 1, 1 ) ), Hash( c + float3( 1, 1, 1 ) ), f.x ), f.y ),
			f.z );
	}

	float ShellNoise( float3 p )
	{
		int octaves = clamp( int( NoiseOctaves + 0.5 ), 1, 8 );
		float sum = 0;
		float amplitude = 0.5;
		float total = 0;
		[loop]
		for ( int n = 0; n < octaves; n++ )
		{
			sum += amplitude * ValueNoise( p );
			total += amplitude;
			p *= 2.03;
			amplitude *= 0.5;
		}
		return sum / total;
	}

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		float2 uv = MaterialUv( i );

		float4 color = Tex( i, Color, uv );
		float3 albedo = color.rgb * ColorTint * i.VertexTint.rgb;

		float3 normalTs = Tex( i, Normal, uv ).rgb * 2.0 - 1.0;
		if ( FlipNormalGreen ) normalTs.y = -normalTs.y;
		normalTs.xy *= NormalScale;
		normalTs = normalize( normalTs );

		// The eye: an iris seen through the cornea, parallax-shifted by the view, its rim darkened, inside the sclera
		if ( UseEye && i.ViewDistance < kProximaEyeDistance )
		{
			float3 view = i.View;
			float3 viewTs = float3( dot( view, normalize( i.TangentU ) ), dot( view, normalize( i.TangentV ) ), dot( view, i.Normal ) );
			float2 centered = ( uv - 0.5 ) * IrisScale;
			float2 parallax = viewTs.xy * ( IrisDepth / max( viewTs.z, 0.001 ) );
			float2 irisUv = centered - parallax + 0.5;
			float2 irisDdx = i.UvDdx * UvScale * IrisScale;
			float2 irisDdy = i.UvDdy * UvScale * IrisScale;

			float radius = length( centered );
			float limbus = smoothstep( 0.2, 0.26, radius );
			float sclera = smoothstep( 0.24, 0.26, radius );

			float3 iris = i.SampleGrad( Iris, irisUv, irisDdx, irisDdy ).rgb * lerp( 1.0, 0.1, limbus * LimbusDarkening );
			albedo = lerp( iris, albedo, sclera );

			float3 irisNormal = i.SampleGrad( Normal, irisUv, irisDdx, irisDdy ).rgb * 2.0 - 1.0;
			if ( FlipNormalGreen ) irisNormal.y = -irisNormal.y;
			irisNormal.xy *= NormalScale;
			normalTs = normalize( lerp( normalize( irisNormal ), float3( 0, 0, 1 ), sclera ) );
		}

		float3 ors = Tex( i, Ors, uv ).rgb;
		o.Albedo = albedo;
		o.Normal = TransformNormal( normalTs, i.Normal, i.TangentU, i.TangentV );
		o.Metalness = Metalness * ors.r;
		o.Roughness = Roughness * ors.g;
		// F0 is 0.08 x Specular for dielectrics (0.04 at the default 0.5), the albedo for metals: the engine's reflections
		// use it too
		o.SpecularScale = lerp( 2.0 * Specular * ors.b, 1.0, o.Metalness );
		o.Specular = Reflections;
		o.AmbientOcclusion = pow( Tex( i, AmbientOcclusion, uv ).r, AmbientOcclusionStrength );
		o.Emission = Tex( i, Emission, uv ).rgb * EmissionStrength;
		o.Opacity = i.VertexTint.a;

		// Light does every light: the engine keeps only its indirect light
		o.DirectLighting = false;

		float coverage = 1;
		if ( UseAlphaTest && color.a < Bayer( i.ScreenPosition.xy ) ) coverage = 0;

		if ( UseShell != 0 )
		{
			if ( i.ViewDistance >= kProximaShellDistance )
			{
				if ( ShellLayer > 0 ) coverage = 0;
			}
			else
			{
				// Fur noise in the mesh's space, pulled along up where the surface faces sideways or down (beards comb down)
				float3 p = i.Varyings.ObjectPosition * NoiseFrequency + float3( 0, 0, 0.2 * ShellLayer );
				p.z += saturate( 1.0 - o.Normal.z ) * BeardDownBias * 10.0;
				float strand = ShellNoise( p ) - Bayer( i.ScreenPosition.xy ) * 0.75;
				if ( strand < ShellLayer ) coverage = 0;
			}
		}
		o.Coverage = coverage;
	}

	// -------------------------------------------------------------------------------------------------------------------
	// Lighting

	static float PgxH( float cosTheta, float n, float cosPhi, float m )
	{
		return saturate( pow( 1.0 - cosTheta, 5.0 * n ) * pow( cosPhi, 5.0 * m ) );
	}

	static float PgxR( float x ) { return 2.0 * ( 1.0 - x ); }

	static float GgxIsotropic( float alpha2, float NdotH )
	{
		float t = 1.0 + ( alpha2 - 1.0 ) * NdotH * NdotH;
		return alpha2 / ( 3.14159265 * t * t );
	}

	static float GgxAnisotropic( float at, float ab, float NdotH, float TdotH, float BdotH )
	{
		float d = TdotH * TdotH / ( at * at ) + BdotH * BdotH / ( ab * ab ) + NdotH * NdotH;
		return 1.0 / ( 3.14159265 * at * ab * d * d );
	}

	/// The light's reflected share, before its colour: diffuse with the surface's diffuse colour, and specular.
	float3 Brdf( SurfaceOutput o, SurfaceInput<Varyings> i, float3 n, float3 v, float3 l )
	{
		float NdotL = dot( n, l );
		float cNdotL = saturate( NdotL );
		if ( cNdotL <= 0.0 ) return 0;

		float roughness = max( o.Roughness, 0.02 );
		float alpha = roughness * roughness;
		float alpha2 = alpha * alpha;

		float3 h = normalize( v + l );
		float cNdotV = saturate( dot( n, v ) );
		float cHdotN = saturate( dot( h, n ) );
		float cHdotL = saturate( dot( h, l ) );
		float cVdotL = saturate( dot( -v, l ) );

		float3 diffuseColor = o.Albedo * ( 1.0 - o.Metalness ) * o.DiffuseScale;
		float3 f0 = lerp( float3( 0.04, 0.04, 0.04 ), o.Albedo, o.Metalness ) * o.SpecularScale;

		// Smith visibility (height-correlated form, 1 / 4 N.L N.V folded in)
		float gl = 1.0 / ( cNdotL + sqrt( alpha2 + ( 1.0 - alpha2 ) * cNdotL * cNdotL ) );
		float gv = 1.0 / ( cNdotV + sqrt( alpha2 + ( 1.0 - alpha2 ) * cNdotV * cNdotV ) );
		float visibility = gl * gv;

		float fresnelPower = pow( 1.0 - cHdotL, 5.0 * PgxR( SpecularFresnelFalloff ) );
		float3 F = f0 + saturate( 2.0 - PgxR( SpecularFresnelFalloff ) ) * ( 1.0 - f0 ) * fresnelPower;

		if ( Quality == 0 )
			return ( diffuseColor * Rho + GgxIsotropic( alpha2, cHdotN ) * visibility * F ) * cNdotL;

		// Diffuse fresnel and retroreflection, as tints toward grazing angles
		float3 rhoF = DiffuseFresnel * DiffuseFresnelTint;
		float alphaF = PgxH( cHdotL, PgxR( DiffuseFresnelFalloff ), cHdotN, PgxR( DiffuseFresnelTangentFalloff ) );
		float3 c1 = lerp( float3( 1, 1, 1 ), rhoF, alphaF );
		if ( Quality >= 2 )
		{
			float3 rhoR = Retroreflection * RetroreflectionTint;
			float alphaR = PgxH( cHdotN, PgxR( RetroreflectionFalloff ), cHdotL, PgxR( RetroreflectionTangentFalloff ) );
			c1 *= lerp( float3( 1, 1, 1 ), rhoR, alphaR );
		}

		// The terminator, smoothed by the half and difference angles
		float thetaH = acos( cHdotN );
		float thetaD = acos( cHdotL );
		float alphaS = saturate( ( 1.0 - pow( 1.0 - thetaD, 3.0 ) ) * ( 1.0 - pow( 1.0 - thetaH, 3.0 ) ) );
		float c2 = lerp( 1.0, smoothstep( 0.0, max( alphaS * SmoothTerminatorLength, 1e-4 ), NdotL ), alphaS * SmoothTerminator );

		// The first lobe, isotropic or stretched along the hair's direction; then the sharp second lobe
		float D1;
		if ( Anisotropy != 0.0 )
		{
			float2 flow = Tex( i, Flow, MaterialUv( i ) ).rg * 2.0 - 1.0;
			float3 t = dot( flow, flow ) > 1e-4 ? flow.x * i.TangentU + flow.y * i.TangentV : i.TangentU;
			t = normalize( t - n * dot( t, n ) );
			float3 b = cross( n, t );
			float at = max( alpha * ( 1.0 + Anisotropy ), 0.001 );
			float ab = max( alpha * ( 1.0 - Anisotropy ), 0.001 );
			D1 = GgxAnisotropic( at, ab, cHdotN, dot( h, t ), dot( h, b ) );
		}
		else
		{
			D1 = GgxIsotropic( alpha2, cHdotN );
		}

		float sharp = max( roughness * LobeRoughnessScale, 0.03 );
		float sharpAlpha = sharp * sharp;
		float D2 = GgxIsotropic( sharpAlpha * sharpAlpha, cHdotN );
		float D = lerp( D1, D2, LobeMix );

		float roughDiffuse = alpha * ( -0.55 + 0.19 / max( NdotL, 1e-4 ) ) * ( 1.0 - sqrt( cVdotL ) ) + 1.0;
		float3 diffuse = diffuseColor * Rho * c1 * roughDiffuse;
		float3 specular = D * visibility * F;
		return ( diffuse + specular ) * c2 * cNdotL;
	}

	/// Fast subsurface transmission: light through the volume toward the viewer, wrapped, thinned by the thickness map.
	float3 Transmission( SurfaceInput<Varyings> i, float3 n, float3 v, float3 l )
	{
		float thickness = Tex( i, Thickness, MaterialUv( i ) ).r;
		float3 through = normalize( l + n * SssDistortion );
		const float wrap = 1.5;
		float facing = saturate( ( dot( v, -through ) + wrap ) / ( 1.0 + wrap ) );
		float thinness = saturate( 1.0 - thickness * 0.8 );
		return ( pow( facing, SssPower ) * SssScale + SssAmbient ) * thinness * ThicknessColor;
	}

	/// The cornea's wet highlight on the eye's smooth geometric normal.
	static float3 Cornea( float3 n, float3 v, float3 l )
	{
		float NdotL = saturate( dot( n, l ) );
		float NdotV = saturate( dot( n, v ) );
		float3 h = normalize( v + l );
		const float alpha2 = 0.05 * 0.05 * 0.05 * 0.05;
		float gl = 1.0 / ( NdotL + sqrt( alpha2 + ( 1.0 - alpha2 ) * NdotL * NdotL ) );
		float gv = 1.0 / ( NdotV + sqrt( alpha2 + ( 1.0 - alpha2 ) * NdotV * NdotV ) );
		float F = 0.04 + 0.96 * pow( 1.0 - saturate( dot( h, l ) ), 5.0 );
		return ( GgxIsotropic( alpha2, saturate( dot( n, h ) ) ) * gl * gv * F * NdotL ).xxx;
	}

	/// One light, from every light loop (the sun's too): Proxima's reflection, transmission and the cornea.
	public float3 Light( SurfaceOutput o, SurfaceInput<Varyings> i, LightSample light )
	{
		float3 n = o.Normal;
		float3 v = i.View;
		float3 l = light.Direction;

		float3 lit = 0;
		if ( light.Visibility > 0.0 ) lit += Brdf( o, i, n, v, l ) * light.Visibility;
		if ( Quality >= 2 && SssScale + SssAmbient > 0.0 && i.ViewDistance < kProximaSssDistance )
			lit += Transmission( i, n, v, l ) * lerp( 1.0, light.Visibility, SssShadowing );
		if ( UseEye && CorneaIntensity > 0.0 && i.ViewDistance < kProximaEyeDistance )
			lit += Cornea( i.Normal, v, l ) * CorneaIntensity * light.Visibility;

		return lit * light.Color * light.Attenuation;
	}
}
