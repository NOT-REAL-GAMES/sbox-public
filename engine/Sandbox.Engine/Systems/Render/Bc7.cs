namespace Sandbox;

/// <summary>
/// BC7 blocks to RGBA8, for reading textures back on the CPU: the image loader doesn't decode BC7, and Borealis compiles colour
/// textures (colour literals included) to it. Follows the format's specification (D3D11 BC7, all eight modes).
/// </summary>
internal static class Bc7
{
	/// <summary>Decode a whole number of blocks (the size a multiple of 4) to RGBA8, row by row.</summary>
	public static void Decode( ReadOnlySpan<byte> blocks, int width, int height, Span<byte> rgba )
	{
		int across = width / 4, down = height / 4;
		Span<byte> texels = stackalloc byte[64];
		for ( int by = 0; by < down; by++ )
		{
			for ( int bx = 0; bx < across; bx++ )
			{
				DecodeBlock( blocks.Slice( (by * across + bx) * 16, 16 ), texels );
				for ( int row = 0; row < 4; row++ )
					texels.Slice( row * 16, 16 ).CopyTo( rgba.Slice( ((by * 4 + row) * width + bx * 4) * 4, 16 ) );
			}
		}
	}

	// Each mode's subsets, partition bits, rotation bits, index selection bits, colour bits, alpha bits, endpoint p-bits,
	// shared p-bits, index bits and second index bits
	static readonly (int Subsets, int Partition, int Rotation, int Selection, int Colour, int Alpha, int EndpointP, int SharedP, int Index, int Index2)[] Modes =
	[
		(3, 4, 0, 0, 4, 0, 1, 0, 3, 0),
		(2, 6, 0, 0, 6, 0, 0, 1, 3, 0),
		(3, 6, 0, 0, 5, 0, 0, 0, 2, 0),
		(2, 6, 0, 0, 7, 0, 1, 0, 2, 0),
		(1, 0, 2, 1, 5, 6, 0, 0, 2, 3),
		(1, 0, 2, 0, 7, 8, 0, 0, 2, 2),
		(1, 0, 0, 0, 7, 7, 1, 0, 4, 0),
		(2, 6, 0, 0, 5, 5, 1, 0, 2, 0),
	];

	/// <summary>One 16 byte block to 16 RGBA8 texels, row by row.</summary>
	public static void DecodeBlock( ReadOnlySpan<byte> block, Span<byte> texels )
	{
		var bits = new Bits( block );
		int mode = 0;
		while ( mode < 8 && bits.Read( 1 ) == 0 ) mode++;
		if ( mode == 8 )
		{
			// Reserved: transparent black
			texels.Slice( 0, 64 ).Clear();
			return;
		}

		var m = Modes[mode];
		int partition = bits.Read( m.Partition );
		int rotation = bits.Read( m.Rotation );
		int selection = bits.Read( m.Selection );

		// Endpoints: red, green and blue of each, then alpha
		int endpoints = m.Subsets * 2;
		Span<int> ends = stackalloc int[6 * 4];
		for ( int channel = 0; channel < 3; channel++ )
			for ( int e = 0; e < endpoints; e++ )
				ends[e * 4 + channel] = bits.Read( m.Colour );
		for ( int e = 0; e < endpoints; e++ )
			ends[e * 4 + 3] = m.Alpha > 0 ? bits.Read( m.Alpha ) : 255;

		int colourBits = m.Colour, alphaBits = m.Alpha;
		if ( m.EndpointP > 0 || m.SharedP > 0 )
		{
			Span<int> p = stackalloc int[6];
			if ( m.EndpointP > 0 )
				for ( int e = 0; e < endpoints; e++ ) p[e] = bits.Read( 1 );
			else
				for ( int s = 0; s < m.Subsets; s++ ) p[s * 2] = p[s * 2 + 1] = bits.Read( 1 );

			for ( int e = 0; e < endpoints; e++ )
			{
				for ( int channel = 0; channel < 3; channel++ ) ends[e * 4 + channel] = (ends[e * 4 + channel] << 1) | p[e];
				if ( m.Alpha > 0 ) ends[e * 4 + 3] = (ends[e * 4 + 3] << 1) | p[e];
			}

			colourBits++;
			if ( m.Alpha > 0 ) alphaBits++;
		}

		for ( int e = 0; e < endpoints; e++ )
		{
			for ( int channel = 0; channel < 3; channel++ ) ends[e * 4 + channel] = Expand( ends[e * 4 + channel], colourBits );
			if ( m.Alpha > 0 ) ends[e * 4 + 3] = Expand( ends[e * 4 + 3], alphaBits );
		}

		// Indices: each subset's anchor texel has one bit fewer
		Span<int> subsetOf = stackalloc int[16];
		for ( int t = 0; t < 16; t++ ) subsetOf[t] = Subset( m.Subsets, partition, t );

		Span<int> index = stackalloc int[16];
		Span<int> index2 = stackalloc int[16];
		for ( int t = 0; t < 16; t++ )
			index[t] = bits.Read( IsAnchor( m.Subsets, partition, t ) ? m.Index - 1 : m.Index );
		if ( m.Index2 > 0 )
			for ( int t = 0; t < 16; t++ )
				index2[t] = bits.Read( t == 0 ? m.Index2 - 1 : m.Index2 );

		for ( int t = 0; t < 16; t++ )
		{
			int s = subsetOf[t];
			int colourIndex = index[t], alphaIndex = index[t], colourWidth = m.Index, alphaWidth = m.Index;
			if ( m.Index2 > 0 )
			{
				if ( selection == 0 ) { alphaIndex = index2[t]; alphaWidth = m.Index2; }
				else { colourIndex = index2[t]; colourWidth = m.Index2; }
			}

			int r = Interpolate( ends[s * 8 + 0], ends[s * 8 + 4], colourIndex, colourWidth );
			int g = Interpolate( ends[s * 8 + 1], ends[s * 8 + 5], colourIndex, colourWidth );
			int b = Interpolate( ends[s * 8 + 2], ends[s * 8 + 6], colourIndex, colourWidth );
			int a = m.Alpha > 0 ? Interpolate( ends[s * 8 + 3], ends[s * 8 + 7], alphaIndex, alphaWidth ) : 255;

			switch ( rotation )
			{
				case 1: (a, r) = (r, a); break;
				case 2: (a, g) = (g, a); break;
				case 3: (a, b) = (b, a); break;
			}

			texels[t * 4] = (byte)r;
			texels[t * 4 + 1] = (byte)g;
			texels[t * 4 + 2] = (byte)b;
			texels[t * 4 + 3] = (byte)a;
		}
	}

	static int Expand( int value, int bits ) => bits >= 8 ? value : (value << (8 - bits)) | (value >> (2 * bits - 8));

	static readonly int[] Weights2 = [0, 21, 43, 64];
	static readonly int[] Weights3 = [0, 9, 18, 27, 37, 46, 55, 64];
	static readonly int[] Weights4 = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

	static int Interpolate( int a, int b, int index, int bits )
	{
		var w = (bits == 2 ? Weights2 : bits == 3 ? Weights3 : Weights4)[index];
		return ((64 - w) * a + w * b + 32) >> 6;
	}

	static int Subset( int subsets, int partition, int texel ) => subsets switch
	{
		2 => (Partitions2[partition] >> texel) & 1,
		3 => Partitions3[partition * 16 + texel],
		_ => 0,
	};

	static bool IsAnchor( int subsets, int partition, int texel ) => texel == 0 || subsets switch
	{
		2 => texel == Anchors2[partition],
		3 => texel == Anchors3a[partition] || texel == Anchors3b[partition],
		_ => false,
	};

	// The 2-subset partitions, a bit a texel (set: the second subset)
	static readonly ushort[] Partitions2 =
	[
		0xCCCC, 0x8888, 0xEEEE, 0xECC8, 0xC880, 0xFEEC, 0xFEC8, 0xEC80, 0xC800, 0xFFEC, 0xFE80, 0xE800, 0xFFE8, 0xFF00, 0xFFF0, 0xF000,
		0xF710, 0x008E, 0x7100, 0x08CE, 0x008C, 0x7310, 0x3100, 0x8CCE, 0x088C, 0x3110, 0x6666, 0x366C, 0x17E8, 0x0FF0, 0x718E, 0x399C,
		0xAAAA, 0xF0F0, 0x5A5A, 0x33CC, 0x3C3C, 0x55AA, 0x9696, 0xA55A, 0x73CE, 0x13C8, 0x324C, 0x3BDC, 0x6996, 0xC33C, 0x9966, 0x0660,
		0x0272, 0x04E4, 0x4E40, 0x2720, 0xC936, 0x936C, 0x39C6, 0x639C, 0x9336, 0x9CC6, 0x817E, 0xE718, 0xCCF0, 0x0FCC, 0x7744, 0xEE22,
	];

	static readonly byte[] Partitions3 =
	[
		0,0,1,1,0,0,1,1,0,2,2,1,2,2,2,2, 0,0,0,1,0,0,1,1,2,2,1,1,2,2,2,1, 0,0,0,0,2,0,0,1,2,2,1,1,2,2,1,1, 0,2,2,2,0,0,2,2,0,0,1,1,0,1,1,1,
		0,0,0,0,0,0,0,0,1,1,2,2,1,1,2,2, 0,0,1,1,0,0,1,1,0,0,2,2,0,0,2,2, 0,0,2,2,0,0,2,2,1,1,1,1,1,1,1,1, 0,0,1,1,0,0,1,1,2,2,1,1,2,2,1,1,
		0,0,0,0,0,0,0,0,1,1,1,1,2,2,2,2, 0,0,0,0,1,1,1,1,1,1,1,1,2,2,2,2, 0,0,0,0,1,1,1,1,2,2,2,2,2,2,2,2, 0,0,1,2,0,0,1,2,0,0,1,2,0,0,1,2,
		0,1,1,2,0,1,1,2,0,1,1,2,0,1,1,2, 0,1,2,2,0,1,2,2,0,1,2,2,0,1,2,2, 0,0,1,1,0,1,1,2,1,1,2,2,1,2,2,2, 0,0,1,1,2,0,0,1,2,2,0,0,2,2,2,0,
		0,0,0,1,0,0,1,1,0,1,1,2,1,1,2,2, 0,1,1,1,0,0,1,1,2,0,0,1,2,2,0,0, 0,0,0,0,1,1,2,2,1,1,2,2,1,1,2,2, 0,0,2,2,0,0,2,2,0,0,2,2,1,1,1,1,
		0,1,1,1,0,1,1,1,0,2,2,2,0,2,2,2, 0,0,0,1,0,0,0,1,2,2,2,1,2,2,2,1, 0,0,0,0,0,0,1,1,0,1,2,2,0,1,2,2, 0,0,0,0,1,1,0,0,2,2,1,0,2,2,1,0,
		0,1,2,2,0,1,2,2,0,0,1,1,0,0,0,0, 0,0,1,2,0,0,1,2,1,1,2,2,2,2,2,2, 0,1,1,0,1,2,2,1,1,2,2,1,0,1,1,0, 0,0,0,0,0,1,1,0,1,2,2,1,1,2,2,1,
		0,0,2,2,1,1,0,2,1,1,0,2,0,0,2,2, 0,1,1,0,0,1,1,0,2,0,0,2,2,2,2,2, 0,0,1,1,0,1,2,2,0,1,2,2,0,0,1,1, 0,0,0,0,2,0,0,0,2,2,1,1,2,2,2,1,
		0,0,0,0,0,0,0,2,1,1,2,2,1,2,2,2, 0,2,2,2,0,0,2,2,0,0,1,2,0,0,1,1, 0,0,1,1,0,0,1,2,0,0,2,2,0,2,2,2, 0,1,2,0,0,1,2,0,0,1,2,0,0,1,2,0,
		0,0,0,0,1,1,1,1,2,2,2,2,0,0,0,0, 0,1,2,0,1,2,0,1,2,0,1,2,0,1,2,0, 0,1,2,0,2,0,1,2,1,2,0,1,0,1,2,0, 0,0,1,1,2,2,0,0,1,1,2,2,0,0,1,1,
		0,0,1,1,1,1,2,2,2,2,0,0,0,0,1,1, 0,1,0,1,0,1,0,1,2,2,2,2,2,2,2,2, 0,0,0,0,0,0,0,0,2,1,2,1,2,1,2,1, 0,0,2,2,1,1,2,2,0,0,2,2,1,1,2,2,
		0,0,2,2,0,0,1,1,0,0,2,2,0,0,1,1, 0,2,2,0,1,2,2,1,0,2,2,0,1,2,2,1, 0,1,0,1,2,2,2,2,2,2,2,2,0,1,0,1, 0,0,0,0,2,1,2,1,2,1,2,1,2,1,2,1,
		0,1,0,1,0,1,0,1,0,1,0,1,2,2,2,2, 0,2,2,2,0,1,1,1,0,2,2,2,0,1,1,1, 0,0,0,2,1,1,1,2,0,0,0,2,1,1,1,2, 0,0,0,0,2,1,1,2,2,1,1,2,2,1,1,2,
		0,2,2,2,0,1,1,1,0,1,1,1,0,2,2,2, 0,0,0,2,1,1,1,2,1,1,1,2,0,0,0,2, 0,1,1,0,0,1,1,0,0,1,1,0,2,2,2,2, 0,0,0,0,0,0,0,0,2,1,1,2,2,1,1,2,
		0,1,1,0,0,1,1,0,2,2,2,2,2,2,2,2, 0,0,2,2,0,0,1,1,0,0,1,1,0,0,2,2, 0,0,2,2,1,1,2,2,1,1,2,2,0,0,2,2, 0,0,0,0,0,0,0,0,0,0,0,0,2,1,1,2,
		0,0,0,2,0,0,0,1,0,0,0,2,0,0,0,1, 0,2,2,2,1,2,2,2,0,2,2,2,1,2,2,2, 0,1,0,1,2,2,2,2,2,2,2,2,2,2,2,2, 0,1,1,1,2,0,1,1,2,2,0,1,2,2,2,0,
	];

	// The anchor texel of the second subset of the 2-subset partitions, and of the second and third of the 3-subset ones
	static readonly byte[] Anchors2 =
	[
		15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 2, 8, 2, 2, 8, 8, 15, 2, 8, 2, 2, 8, 8, 2, 2,
		15, 15, 6, 8, 2, 8, 15, 15, 2, 8, 2, 2, 2, 15, 15, 6, 6, 2, 6, 8, 15, 15, 2, 2, 15, 15, 15, 15, 15, 2, 2, 15,
	];

	static readonly byte[] Anchors3a =
	[
		3, 3, 15, 15, 8, 3, 15, 15, 8, 8, 6, 6, 6, 5, 3, 3, 3, 3, 8, 15, 3, 3, 6, 10, 5, 8, 8, 6, 8, 5, 15, 15,
		8, 15, 3, 5, 6, 10, 8, 15, 15, 3, 15, 5, 15, 15, 15, 15, 3, 15, 5, 5, 5, 8, 5, 10, 5, 10, 8, 13, 15, 12, 3, 3,
	];

	static readonly byte[] Anchors3b =
	[
		15, 8, 8, 3, 15, 15, 3, 8, 15, 15, 15, 15, 15, 15, 15, 8, 15, 8, 15, 3, 15, 8, 15, 8, 3, 15, 6, 10, 15, 15, 10, 8,
		15, 3, 15, 10, 10, 8, 9, 10, 6, 15, 8, 15, 3, 6, 6, 8, 15, 3, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 3, 15, 15, 8,
	];

	// Reads a block's bits, lowest first
	ref struct Bits( ReadOnlySpan<byte> block )
	{
		readonly ulong low = BitConverter.ToUInt64( block ), high = BitConverter.ToUInt64( block.Slice( 8 ) );
		int at;

		public int Read( int count )
		{
			if ( count == 0 ) return 0;
			ulong value;
			if ( at >= 64 ) value = high >> (at - 64);
			else if ( at + count <= 64 ) value = low >> at;
			else value = (low >> at) | (high << (64 - at));
			at += count;
			return (int)(value & ((1ul << count) - 1));
		}
	}
}
