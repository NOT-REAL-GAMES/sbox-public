using Borealis;
using BorealisTests.Headless;
using System;
using static BorealisTests.TestScenes;

namespace BorealisTests;

/// <summary>
/// Split Radiance Cascades: the conventions its passes share (<see cref="SplitRcMath"/>, which mirrors
/// sbox/classes/split_rc.slangh), and which frames run them.
/// </summary>
[TestClass]
public class GlobalIlluminationTests
{
	/// <summary>
	/// A key holds its cell and level of detail, is never the empty slot's zero, and wraps a cell the same wherever it is.
	/// </summary>
	[TestMethod]
	public void KeysHoldTheirCell()
	{
		for ( int cascade = 0; cascade < SplitRcMath.Cascades; cascade++ )
		{
			var mask = (int)SplitRcMath.AxisMask( cascade );
			foreach ( var cell in new[] { new Vector3Int( 0, 0, 0 ), new Vector3Int( 5, 17, 3 ), new Vector3Int( -1, -40, 63 ), new Vector3Int( 1000, -1000, 511 ) } )
			{
				for ( int lod = 0; lod < SplitRcMath.MaxLod; lod += 5 )
				{
					var key = SplitRcMath.MakeKey( cell, cascade, lod );
					Assert.AreNotEqual( 0u, key );
					Assert.AreEqual( lod, SplitRcMath.KeyLod( key ) );
					Assert.AreEqual( new Vector3Int( cell.x & mask, cell.y & mask, cell.z & mask ), SplitRcMath.KeyCell( key ) );
					Assert.AreEqual( key, SplitRcMath.MakeKey( cell + new Vector3Int( mask + 1, -(mask + 1), 2 * (mask + 1) ), cascade, lod ), "a wrap away is the same key" );
				}
			}
		}
	}

	/// <summary>
	/// The probe above a probe, found from its key alone, is the one whose cell holds the same position: the passes that
	/// walk up from a probe and the ones that start from a surface agree, on both sides of the origin.
	/// </summary>
	[TestMethod]
	public void ParentKeysMatchPositions()
	{
		const float spacing = 8;
		var random = new Random( 7 );
		for ( int i = 0; i < 2000; i++ )
		{
			var position = new Vector3( random.Next( -4000, 4000 ), random.Next( -4000, 4000 ), random.Next( -4000, 4000 ) ) + new Vector3( 0.37f, 0.61f, 0.13f );
			var lod = random.Next( 0, 4 );
			for ( int cascade = 0; cascade < SplitRcMath.Cascades - 1; cascade++ )
			{
				var key = SplitRcMath.MakeKey( SplitRcMath.Cell( position, spacing, cascade, lod ), cascade, lod );
				var above = SplitRcMath.MakeKey( SplitRcMath.Cell( position, spacing, cascade + 1, lod ), cascade + 1, lod );
				Assert.AreEqual( above, SplitRcMath.ParentKey( key, cascade ), $"cascade {cascade}, lod {lod}, at {position}" );
			}
		}
	}

	/// <summary>
	/// Directions map onto the square and back, and every index's own direction lands in its cell.
	/// </summary>
	[TestMethod]
	public void DirectionsRoundTrip()
	{
		var random = new Random( 11 );
		for ( int i = 0; i < 1000; i++ )
		{
			var direction = new Vector3( (float)random.NextDouble() * 2 - 1, (float)random.NextDouble() * 2 - 1, (float)random.NextDouble() * 2 - 1 );
			if ( direction.Length < 0.1f ) continue;
			direction = direction.Normal;

			var uv = SplitRcMath.EncodeDirection( direction );
			Assert.IsTrue( uv.x >= 0 && uv.x < 1 && uv.y >= 0 && uv.y <= 1, $"{uv} is on the square" );
			Assert.IsTrue( (SplitRcMath.DecodeDirection( uv ) - direction).Length < 1e-3f, $"{direction} came back as {SplitRcMath.DecodeDirection( uv )}" );
		}

		for ( int cascade = 0; cascade < SplitRcMath.Cascades; cascade++ )
		{
			var count = SplitRcMath.Directions( cascade );
			for ( int index = 0; index < count; index++ )
			{
				var direction = SplitRcMath.IndexDirection( index, cascade );
				Assert.IsTrue( MathF.Abs( direction.Length - 1 ) < 1e-4f );
				Assert.AreEqual( index, SplitRcMath.DirectionIndex( SplitRcMath.EncodeDirection( direction ), cascade ) );
			}
		}
	}

	/// <summary>
	/// The four directions of a cascade that merge into one of the cascade below are 4d to 4d + 3 (the Morton order the
	/// merge and its pre-averaging count on), and each cascade has four times the directions of the one below.
	/// </summary>
	[TestMethod]
	public void DirectionsNestFourToOne()
	{
		Assert.AreEqual( 32, SplitRcMath.Directions( 0 ) );
		var random = new Random( 3 );
		for ( int i = 0; i < 2000; i++ )
		{
			var uv = new Vector2( (float)random.NextDouble(), (float)random.NextDouble() );
			for ( int cascade = 0; cascade < SplitRcMath.Cascades - 1; cascade++ )
			{
				Assert.AreEqual( SplitRcMath.Directions( cascade ) * 4, SplitRcMath.Directions( cascade + 1 ) );
				Assert.AreEqual( SplitRcMath.DirectionIndex( uv, cascade ), SplitRcMath.DirectionIndex( uv, cascade + 1 ) / 4 );
				Assert.AreEqual( SplitRcMath.Directions( cascade ), SplitRcMath.MergedDirections( cascade + 1 ), "a cascade keeps merged what the one below reads" );
			}
		}
	}

	/// <summary>
	/// A ray's cascade is the one whose interval it ends in: the intervals grow four times a cascade and twice a level of
	/// detail, and the last has no end.
	/// </summary>
	[TestMethod]
	public void RaysSplitByInterval()
	{
		const float spacing = 8, rayLength = 1.6f;
		Assert.AreEqual( 12.8f, SplitRcMath.IntervalEnd( spacing, rayLength, 0, 0 ), 1e-4f );
		Assert.AreEqual( 51.2f, SplitRcMath.IntervalEnd( spacing, rayLength, 1, 0 ), 1e-4f );
		Assert.AreEqual( 25.6f, SplitRcMath.IntervalEnd( spacing, rayLength, 0, 1 ), 1e-4f );
		Assert.IsTrue( float.IsPositiveInfinity( SplitRcMath.IntervalEnd( spacing, rayLength, SplitRcMath.Cascades - 1, 0 ) ) );

		Assert.AreEqual( 0, SplitRcMath.CascadeOf( 5, spacing, rayLength, 0 ) );
		Assert.AreEqual( 1, SplitRcMath.CascadeOf( 20, spacing, rayLength, 0 ) );
		Assert.AreEqual( 0, SplitRcMath.CascadeOf( 20, spacing, rayLength, 1 ), "a level of detail up, the same ray ends in cascade 0" );
		Assert.AreEqual( 2, SplitRcMath.CascadeOf( 100, spacing, rayLength, 0 ) );
		Assert.AreEqual( 3, SplitRcMath.CascadeOf( 1e6f, spacing, rayLength, 0 ) );
	}

	/// <summary>
	/// Level of detail 0 ends at the distance given and each after it at twice the one before, by the Chebyshev distance to
	/// the camera, and each blends towards the next over its last tenth.
	/// </summary>
	[TestMethod]
	public void LevelsOfDetailFollowDistance()
	{
		const float lodDistance = 100, overlap = 0.9f;
		var camera = new Vector3( 10, 20, 30 );
		Assert.AreEqual( (0, 0f), SplitRcMath.SelectLod( camera + new Vector3( 50, -20, 5 ), camera, lodDistance, overlap ) );
		Assert.AreEqual( 0, SplitRcMath.SelectLod( camera + new Vector3( 70, 70, 70 ), camera, lodDistance, overlap ).Lod, "Chebyshev: the largest axis, not the length" );
		Assert.AreEqual( (1, 0f), SplitRcMath.SelectLod( camera + new Vector3( 0, 120, 0 ), camera, lodDistance, overlap ) );
		Assert.AreEqual( 4, SplitRcMath.SelectLod( camera + new Vector3( 0, 0, -900 ), camera, lodDistance, overlap ).Lod, "level 4 is from 800 to 1600" );

		var (lod, blend) = SplitRcMath.SelectLod( camera + new Vector3( 195, 0, 0 ), camera, lodDistance, overlap );
		Assert.AreEqual( 1, lod );
		Assert.IsTrue( blend > 0 && blend < 1, $"{blend}: past 0.9 of where the level ends, it blends into the next" );
		Assert.AreEqual( 0f, SplitRcMath.SelectLod( camera + new Vector3( 170, 0, 0 ), camera, lodDistance, overlap ).Blend );
	}

	/// <summary>
	/// Each cascade's pool is a quarter of the one below, a power of two, and its part of every buffer starts where the one
	/// below ends.
	/// </summary>
	[TestMethod]
	public void PoolsLayOutEndToEnd()
	{
		Span<int> pools = stackalloc int[SplitRcMath.Cascades];
		for ( int quality = 0; quality <= 2; quality++ )
		{
			SplitRcMath.Pools( quality, pools );
			var probes = 0;
			var deposits = 0;
			var cones = 0;
			for ( int cascade = 0; cascade < SplitRcMath.Cascades; cascade++ )
			{
				Assert.IsTrue( System.Numerics.BitOperations.IsPow2( pools[cascade] ), "the hashmaps mask by their size" );
				if ( cascade > 0 ) Assert.AreEqual( pools[cascade - 1] / 4, pools[cascade] );
				Assert.AreEqual( probes, SplitRcMath.ProbeBase( pools, cascade ) );
				probes += pools[cascade];
				deposits += pools[cascade] * SplitRcMath.Directions( cascade );
				cones += pools[cascade] * SplitRcMath.MergedDirections( cascade );
			}

			Assert.AreEqual( probes, SplitRcMath.Probes( pools ) );
			Assert.AreEqual( deposits, SplitRcMath.AccumEntries( pools ) );
			Assert.AreEqual( cones, SplitRcMath.MergedEntries( pools ) );

			var atlas = SplitRcMath.AtlasSize( pools[0] );
			Assert.IsTrue( atlas.x / SplitRcMath.AtlasTile * (atlas.y / SplitRcMath.AtlasTile) >= pools[0], "a tile for every cascade 0 probe" );
		}
	}

	static int Dispatches( FrameCapture frame ) => frame.Commands.Count( c => c.Op == GpuOp.Dispatch && (c.In( "Split RC Probes" ) || c.In( "Split RC Trace" ) || c.In( "Split RC Merge" ) || c.In( "Split RC Resolve" )) );

	/// <summary>
	/// Off, as it is unless a host turns it on, a frame runs none of the cascades' passes and keeps nothing for them. On,
	/// a camera's frame runs them, the probes' reset only on the first, and keeps the lit frame for the next; a reflection's
	/// frame runs none. Off again, what they kept is released.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void OnlyLitFramesRunTheCascades()
	{
		var world = new RenderWorld();
		world.Add( new MeshObject( TestMesh( false ), new Transform( new Vector3( 20, 0, 0 ) ) ) );
		using var target = ViewTarget.Create( new Vector2Int( 64, 64 ) );
		using var system = new RenderSystem();

		(int Dispatches, int Copies) Frame( RenderView view )
		{
			using var frame = HeadlessRenderHost.Headless.Capture();
			RenderHost.Current.NextFrame();
			system.Render( world, view, target );
			return (Dispatches( frame ), frame.Commands.Count( c => c.Op == GpuOp.CopyTexture && c.Texture?.Width == 64 && c.Source == target.Color ));
		}

		RenderView View( bool reflection = false )
		{
			var view = LookingDownX();
			view.Viewport = new Rect( 0, 0, 64, 64 );
			view.Reflection = reflection;
			view.Update();
			return view;
		}

		try
		{
			Assert.AreEqual( 0, Frame( View() ).Dispatches, "off by default" );
			Assert.IsNull( system.GlobalIllumination.Output );

			HeadlessRenderHost.Illumination = new GlobalIlluminationSettings { Enabled = true };
			var first = Frame( View() );
			Assert.IsTrue( first.Dispatches > 0, "on, the cascades' passes run" );
			Assert.AreEqual( 1, first.Copies, "and the lit frame is kept for the next frame's rays" );

			var second = Frame( View() );
			Assert.AreEqual( first.Dispatches - SplitRcMath.Cascades, second.Dispatches, "the probes are reset once, a cascade a pass" );

			Assert.AreEqual( 0, Frame( View( reflection: true ) ).Dispatches, "a reflection isn't lit by them" );
			Assert.AreEqual( second.Dispatches, Frame( View() ).Dispatches, "and the camera's next frame goes on with the probes it had" );

			HeadlessRenderHost.Illumination = default;
			Assert.AreEqual( 0, Frame( View() ).Dispatches, "off again, none of them run" );
			Assert.IsNull( system.GlobalIllumination.Output );
		}
		finally
		{
			HeadlessRenderHost.Illumination = default;
		}
	}
}
