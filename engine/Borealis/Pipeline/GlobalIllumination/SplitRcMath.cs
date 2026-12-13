namespace Borealis;

/// <summary>
/// The conventions Split Radiance Cascades' passes share: probe keys, directions, intervals, levels of detail and where each
/// cascade's data starts in the buffers. It mirrors <c>sbox/classes/split_rc.slangh</c>: change both.
/// After Freeman, Sannikov and Pitt-Francis, "Split Radiance Cascades: Real-Time Global Illumination via Sparse Radiance
/// Probes" (arXiv 2607.20384); section and algorithm numbers are the paper's.
/// </summary>
internal static class SplitRcMath
{
	/// <summary>Cascades (N, section 7). The branching factor and the length scaling are both 4.</summary>
	public const int Cascades = 4;

	/// <summary>Cascade 0's directions are a grid twice this wide and this high over the equal-area map (<c>RC_BASE_THETA</c>).</summary>
	public const int BaseTheta = 4;

	/// <summary>Cascade 0's directions; each cascade has four times those of the one below.</summary>
	public const int BaseDirections = 32;

	/// <summary>Levels of detail a key can name (<c>RC_MAX_LOD</c>).</summary>
	public const int MaxLod = 16;

	/// <summary>An index that names no probe (<c>RC_NONE</c>).</summary>
	public const uint None = 0xffffffff;

	/// <summary>A probe's record (<c>RC_PROBE_BYTES</c>).</summary>
	public const int ProbeBytes = 48;

	/// <summary>One direction's deposits (<c>RC_ACCUM_BYTES</c>).</summary>
	public const int AccumBytes = 16;

	/// <summary>One merged cone (<c>RC_MERGED_BYTES</c>).</summary>
	public const int MergedBytes = 8;

	/// <summary>A probe's tile in the irradiance atlas: a 6x6 octahedral map and its border (<c>RC_ATLAS_TILE</c>).</summary>
	public const int AtlasTile = 8;

	/// <summary>Tiles along the atlas (<c>RC_ATLAS_TILES_PER_ROW</c>).</summary>
	public const int AtlasTilesPerRow = 256;

	/// <summary>
	/// The most the distance LOD 0 ends at can be, in cascade 0 probe spacings. Each LOD ends at twice the distance of the
	/// one before and its cells are twice the size, so every LOD's shell is twice this many cells across: a quarter of the
	/// 512 a key's axis wraps at, which leaves room for probes the camera has since moved away from.
	/// </summary>
	public const float MaxLodDistance = 64;

	/// <summary>Directions of a cascade.</summary>
	public static int Directions( int cascade ) => BaseDirections << (2 * cascade);

	/// <summary>
	/// Directions a cascade keeps merged: cascade 0 its own, the others theirs averaged four to one, which is all the
	/// cascade below reads (pre-averaging, section 6).
	/// </summary>
	public static int MergedDirections( int cascade ) => cascade == 0 ? BaseDirections : Directions( cascade - 1 );

	/// <summary>The bits of a cell coordinate a cascade's keys keep: one fewer each cascade, as its cells are twice the size.</summary>
	public static uint AxisMask( int cascade ) => (512u >> cascade) - 1;

	/// <summary>
	/// A probe's key: its cell, wrapped, and its level of detail. Never zero, which is an empty hashmap slot.
	/// </summary>
	public static uint MakeKey( Vector3Int cell, int cascade, int lod )
	{
		var mask = AxisMask( cascade );
		return 0x80000000u | ((uint)lod << 27) | (((uint)cell.z & mask) << 18) | (((uint)cell.y & mask) << 9) | ((uint)cell.x & mask);
	}

	/// <summary>A key's cell, as wrapped.</summary>
	public static Vector3Int KeyCell( uint key ) => new( (int)(key & 511), (int)((key >> 9) & 511), (int)((key >> 18) & 511) );

	/// <summary>A key's level of detail.</summary>
	public static int KeyLod( uint key ) => (int)((key >> 27) & 15);

	/// <summary>
	/// The key of the probe of the cascade above nearest a probe of <paramref name="cascade"/>: the cell that holds it
	/// (Nearest, algorithm 1).
	/// </summary>
	public static uint ParentKey( uint key, int cascade )
	{
		var cell = KeyCell( key );
		return MakeKey( new Vector3Int( cell.x >> 1, cell.y >> 1, cell.z >> 1 ), cascade + 1, KeyLod( key ) );
	}

	/// <summary>The distance between a cascade's probes: twice the cascade below's, and twice the level of detail below's.</summary>
	public static float Spacing( float baseSpacing, int cascade, int lod ) => baseSpacing * (1 << (cascade + lod));

	/// <summary>The cell of a cascade that holds a position. Its probe is at the cell's middle.</summary>
	public static Vector3Int Cell( Vector3 position, float baseSpacing, int cascade, int lod )
	{
		var spacing = Spacing( baseSpacing, cascade, lod );
		return new Vector3Int( (int)MathF.Floor( position.x / spacing ), (int)MathF.Floor( position.y / spacing ), (int)MathF.Floor( position.z / spacing ) );
	}

	/// <summary>
	/// Where a cascade's interval ends along a ray: <paramref name="rayLength"/> probe spacings at cascade 0 (t0), four times
	/// further each cascade, and without end for the last, which takes the sky.
	/// </summary>
	public static float IntervalEnd( float baseSpacing, float rayLength, int cascade, int lod )
	{
		if ( cascade + 1 >= Cascades ) return float.PositiveInfinity;
		return rayLength * baseSpacing * (1 << lod) * (1 << (2 * cascade));
	}

	/// <summary>
	/// The cascade a ray that ends <paramref name="distance"/> along deposits its radiance in (section 5): the cascades
	/// below it learn that their intervals are clear, the ones above nothing.
	/// </summary>
	public static int CascadeOf( float distance, float baseSpacing, float rayLength, int lod )
	{
		for ( int cascade = 0; cascade < Cascades - 1; cascade++ )
		{
			if ( distance <= IntervalEnd( baseSpacing, rayLength, cascade, lod ) ) return cascade;
		}

		return Cascades - 1;
	}

	/// <summary>
	/// A position's level of detail, from the binary logarithm of its Chebyshev distance to the camera, and how far it is
	/// into the overlap with the next level, which starts at <paramref name="overlap"/> of the distance this one ends at
	/// (section 4.1). Level 0 ends at <paramref name="lodDistance"/>, and each level after it at twice the one before.
	/// </summary>
	public static (int Lod, float Blend) SelectLod( Vector3 position, Vector3 camera, float lodDistance, float overlap )
	{
		var offset = position - camera;
		var distance = MathF.Max( MathF.Abs( offset.x ), MathF.Max( MathF.Abs( offset.y ), MathF.Abs( offset.z ) ) );
		var level = MathF.Max( MathF.Log2( MathF.Max( distance, 1e-6f ) / lodDistance ) + 1, 0 );
		var lod = Math.Min( (int)level, MaxLod - 2 );
		var band = MathF.Max( -MathF.Log2( Math.Clamp( overlap, 0.5f, 0.999f ) ), 1e-3f );
		return (lod, Math.Clamp( (level - lod - (1 - band)) / band, 0, 1 ));
	}

	/// <summary>The equal-area map of a direction onto the unit square (algorithm 2).</summary>
	public static Vector2 EncodeDirection( Vector3 direction )
	{
		var turn = MathF.Atan2( direction.y, direction.x ) / MathF.Tau;
		return new Vector2( turn - MathF.Floor( turn ), Math.Clamp( (direction.z + 1) * 0.5f, 0, 1 ) );
	}

	/// <summary>The direction at a point of the unit square (algorithm 2).</summary>
	public static Vector3 DecodeDirection( Vector2 uv )
	{
		var phi = uv.x * MathF.Tau;
		var z = 2 * uv.y - 1;
		var r = MathF.Sqrt( MathF.Max( 1 - z * z, 0 ) );
		return new Vector3( r * MathF.Cos( phi ), r * MathF.Sin( phi ), z );
	}

	/// <summary>
	/// A direction's index in a cascade, in Morton order: the four directions of the cascade above that merge into direction
	/// d of this one are 4d to 4d + 3 there (section 6, Merging).
	/// </summary>
	public static int DirectionIndex( Vector2 uv, int cascade )
	{
		var theta = BaseTheta << cascade;
		var x = Math.Min( (uint)(Math.Clamp( uv.x, 0, 1 ) * 2 * theta), (uint)(2 * theta - 1) );
		var y = Math.Min( (uint)(Math.Clamp( uv.y, 0, 1 ) * theta), (uint)(theta - 1) );
		return (int)(Part1By1( x ) | (Part1By1( y ) << 1));
	}

	/// <summary>The direction at the middle of an index's cell.</summary>
	public static Vector3 IndexDirection( int index, int cascade )
	{
		var theta = BaseTheta << cascade;
		var x = Compact1By1( (uint)index );
		var y = Compact1By1( (uint)index >> 1 );
		return DecodeDirection( new Vector2( (x + 0.5f) / (2 * theta), (y + 0.5f) / theta ) );
	}

	static uint Part1By1( uint x )
	{
		x &= 0x0000ffff;
		x = (x ^ (x << 8)) & 0x00ff00ff;
		x = (x ^ (x << 4)) & 0x0f0f0f0f;
		x = (x ^ (x << 2)) & 0x33333333;
		x = (x ^ (x << 1)) & 0x55555555;
		return x;
	}

	static uint Compact1By1( uint x )
	{
		x &= 0x55555555;
		x = (x ^ (x >> 1)) & 0x33333333;
		x = (x ^ (x >> 2)) & 0x0f0f0f0f;
		x = (x ^ (x >> 4)) & 0x00ff00ff;
		x = (x ^ (x >> 8)) & 0x0000ffff;
		return x;
	}

	/// <summary>
	/// The probes in each cascade's pool at a quality from 0 to 2: a quarter as many each cascade, as its probes are twice
	/// as far apart over surfaces, which makes every cascade as many directions in all.
	/// </summary>
	public static void Pools( int quality, Span<int> pools )
	{
		var first = 16384 << Math.Clamp( quality, 0, 2 );
		for ( int cascade = 0; cascade < Cascades; cascade++ ) pools[cascade] = first >> (2 * cascade);
	}

	/// <summary>Probes in the cascades below one, which is where its own start in every buffer.</summary>
	public static int ProbeBase( ReadOnlySpan<int> pools, int cascade )
	{
		var count = 0;
		for ( int i = 0; i < cascade; i++ ) count += pools[i];
		return count;
	}

	/// <summary>Probes in every pool.</summary>
	public static int Probes( ReadOnlySpan<int> pools ) => ProbeBase( pools, Cascades );

	/// <summary>Directions over every pool, each with <see cref="AccumBytes"/> of deposits.</summary>
	public static int AccumEntries( ReadOnlySpan<int> pools )
	{
		var count = 0;
		for ( int i = 0; i < Cascades; i++ ) count += pools[i] * Directions( i );
		return count;
	}

	/// <summary>Merged directions over every pool, each a cone of <see cref="MergedBytes"/>.</summary>
	public static int MergedEntries( ReadOnlySpan<int> pools )
	{
		var count = 0;
		for ( int i = 0; i < Cascades; i++ ) count += pools[i] * MergedDirections( i );
		return count;
	}

	/// <summary>Slots in a cascade's hashmap: twice its pool, so lookups stay short.</summary>
	public static int HashSlots( ReadOnlySpan<int> pools, int cascade ) => pools[cascade] * 2;

	/// <summary>The irradiance atlas's size in texels for a cascade 0 pool.</summary>
	public static Vector2Int AtlasSize( int probes ) => new( AtlasTilesPerRow * AtlasTile, (probes + AtlasTilesPerRow - 1) / AtlasTilesPerRow * AtlasTile );
}
