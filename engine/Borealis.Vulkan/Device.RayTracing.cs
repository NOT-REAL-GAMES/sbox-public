using Borealis.Vulkan.Bindings;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Vulkan;

/// <summary>A scene of opaque triangles, ready to bind for inline ray queries.</summary>
public sealed class RayTracingScene : IDisposable
{
	internal readonly Device Device;
	internal readonly ulong Bottom, Top, Pool, Set;
	internal readonly BufferHandle BottomStorage, TopStorage;
	internal readonly SyncPoint Build;
	int disposed;

	internal RayTracingScene( Device device, ulong bottom, ulong top, BufferHandle bottomStorage, BufferHandle topStorage, ulong pool, ulong set, SyncPoint build )
	{
		(Device, Bottom, Top, BottomStorage, TopStorage) = (device, bottom, top, bottomStorage, topStorage);
		(Pool, Set, Build) = (pool, set, build);
	}

	internal bool IsDisposed => Volatile.Read( ref disposed ) != 0;
	internal void Invalidate() => Volatile.Write( ref disposed, 1 );

	/// <summary>Release the scene once previously recorded GPU work has finished.</summary>
	public void Dispose()
	{
		if ( Interlocked.Exchange( ref disposed, 1 ) == 0 ) Device.RetireRayTracingScene( this );
	}
}

public sealed unsafe partial class Device
{
	const uint RayTracingInput = Bindings.Vk.BufferShaderDeviceAddress | Bindings.Vk.BufferAccelerationStructureBuildInputReadOnly;
	readonly HashSet<RayTracingScene> rayTracingScenes = new();
	BindingLayoutHandle rayTracingSceneLayout;

	/// <summary>The device-owned scene layout for <see cref="ShaderAbi.RaytracingSet"/>. Invalid without inline ray query support.</summary>
	public BindingLayoutHandle RayTracingSceneLayout
	{
		get
		{
			if ( !SupportsRayQueries ) return default;
			lock ( rayTracingScenes )
			{
				ObjectDisposedException.ThrowIf( disposed, this );
				if ( !rayTracingSceneLayout.IsValid )
					rayTracingSceneLayout = CreateBindingLayout( [new( ShaderAbi.RayTracingSceneBinding, BindingType.AccelerationStructure, ShaderStages.Compute )] );
				return rayTracingSceneLayout;
			}
		}
	}

	[StructLayout( LayoutKind.Sequential )]
	struct RayTracingInstance
	{
		public fixed float Transform[12];
		public uint IndexAndMask, RecordOffsetAndFlags;
		public ulong Reference;
	}

	/// <summary>
	/// Build one bottom-level mesh and one top-level identity instance. The input is a non-indexed triangle list of
	/// tightly packed world-space XYZ floats. Committed primitive indices address triangles in the original order.
	/// </summary>
	public RayTracingScene CreateRayTracingScene( ReadOnlySpan<float> positions )
	{
		if ( !SupportsRayQueries ) throw new NotSupportedException( "This device does not support inline ray queries." );
		if ( positions.Length == 0 || positions.Length % 9 != 0 || positions.Length > int.MaxValue / sizeof( float ) )
			throw new ArgumentException( "Pass a non-empty triangle list with nine floats per triangle.", nameof( positions ) );
		if ( !TryLease() ) throw new ObjectDisposedException( nameof( Device ) );

		BufferHandle vertices = default, instances = default, scratch = default;
		BufferHandle bottomStorage = default, topStorage = default;
		ulong bottom = 0, top = 0, pool = 0;
		try
		{
			var layout = RayTracingSceneLayout;
			var vertexBytes = MemoryMarshal.AsBytes( positions );
			vertices = CreateBufferWithUsage( new BufferInfo { Size = vertexBytes.Length, Memory = MemoryLocation.Upload, Name = "Ray query triangle positions" }, RayTracingInput, pinned: true );
			vertexBytes.CopyTo( Map( vertices ) );

			var triangles = new VkAccelerationStructureGeometryKHR
			{
				sType = VkStructureType.AccelerationStructureGeometryKhr,
				geometryType = Bindings.Vk.GeometryTriangles,
				flags = Bindings.Vk.GeometryOpaque,
			};
			triangles.geometry.triangles = new VkAccelerationStructureGeometryTrianglesDataKHR
			{
				sType = VkStructureType.AccelerationStructureGeometryTrianglesDataKhr,
				vertexFormat = VkFormat.R32G32B32Sfloat,
				vertexData = RayTracingAddress( vertices ),
				vertexStride = 3 * sizeof( float ),
				maxVertex = (uint)(positions.Length / 3 - 1),
				indexType = Bindings.Vk.IndexTypeNoneKhr,
			};

			var triangleCount = (uint)(positions.Length / 9);
			var bottomBuild = RayTracingBuildInfo( Bindings.Vk.AccelerationStructureBottomLevel, &triangles );
			var bottomSizes = RayTracingBuildSizes( &bottomBuild, triangleCount );
			bottom = CreateAccelerationStructure( bottomBuild.type, bottomSizes.accelerationStructureSize, "Ray query BLAS", out bottomStorage );
			bottomBuild.dstAccelerationStructure = bottom;

			var bottomAddress = new VkAccelerationStructureDeviceAddressInfoKHR { sType = VkStructureType.AccelerationStructureDeviceAddressInfoKhr, accelerationStructure = bottom };
			var instance = new RayTracingInstance
			{
				// Instance index occupies the low 24 bits and the traversal mask occupies the high 8 bits.
				IndexAndMask = 0xff000000,
				Reference = Vk.vkGetAccelerationStructureDeviceAddressKHR( Vk.Device, &bottomAddress ),
			};
			if ( instance.Reference == 0 ) throw new InvalidOperationException( "The ray query BLAS has no device address." );
			instance.Transform[0] = instance.Transform[5] = instance.Transform[10] = 1;
			// A contiguous instance array must begin at a 16-byte-aligned device address.
			instances = CreateBufferWithUsage( new BufferInfo { Size = sizeof( RayTracingInstance ) + 15, Memory = MemoryLocation.Upload, Name = "Ray query instance" }, RayTracingInput, pinned: true );
			var instanceAddress = RayTracingAddress( instances );
			var instanceOffset = (int)((16 - instanceAddress % 16) % 16);
			MemoryMarshal.Write( Map( instances )[instanceOffset..], in instance );

			var geometry = new VkAccelerationStructureGeometryKHR
			{
				sType = VkStructureType.AccelerationStructureGeometryKhr,
				geometryType = Bindings.Vk.GeometryInstances,
			};
			geometry.geometry.instances = new VkAccelerationStructureGeometryInstancesDataKHR
			{
				sType = VkStructureType.AccelerationStructureGeometryInstancesDataKhr,
				data = instanceAddress + (ulong)instanceOffset,
			};
			var topBuild = RayTracingBuildInfo( Bindings.Vk.AccelerationStructureTopLevel, &geometry );
			var topSizes = RayTracingBuildSizes( &topBuild, 1 );
			top = CreateAccelerationStructure( topBuild.type, topSizes.accelerationStructureSize, "Ray query TLAS", out topStorage );
			topBuild.dstAccelerationStructure = top;

			var alignment = Math.Max( 1u, AccelerationStructureScratchAlignment );
			var scratchBytes = Math.Max( 1ul, Math.Max( bottomSizes.buildScratchSize, topSizes.buildScratchSize ) );
			var scratchSize = checked((long)(scratchBytes + alignment - 1));
			scratch = CreateBufferWithUsage( new BufferInfo { Size = scratchSize, Usage = BufferUsage.Storage, Memory = MemoryLocation.Device, Name = "Ray query build scratch" }, Bindings.Vk.BufferShaderDeviceAddress, pinned: true );
			var scratchAddress = RayTracingAddress( scratch );
			bottomBuild.scratchData = topBuild.scratchData = scratchAddress + (alignment - scratchAddress % alignment) % alignment;

			var set = AllocateRayTracingSceneSet( layout, top, out pool );
			var list = BeginCommandList( QueueType.Graphics, "Build ray query scene" );
			try
			{
				list.BuildRayTracingStructure( &bottomBuild, triangleCount );
				var buildStage = (PipelineStage)Bindings.Vk.Stage2AccelerationStructureBuild;
				var read = (MemoryAccess)Bindings.Vk.Access2AccelerationStructureRead;
				var write = (MemoryAccess)Bindings.Vk.Access2AccelerationStructureWrite;
				list.Barrier( buildStage, write, buildStage, read | write );
				list.BuildRayTracingStructure( &topBuild, 1 );
				list.Barrier( buildStage, write, PipelineStage.ComputeShader, read );
			}
			catch
			{
				list.Discard();
				throw;
			}

			var built = Submit( list );
			var scene = new RayTracingScene( this, bottom, top, bottomStorage, topStorage, pool, set, built );
			lock ( rayTracingScenes ) rayTracingScenes.Add( scene );
			return scene;
		}
		catch
		{
			if ( pool != 0 || bottom != 0 || top != 0 ) Defer( () => FreeRayTracingStructures( pool, top, bottom ) );
			if ( topStorage.IsValid ) Destroy( topStorage );
			if ( bottomStorage.IsValid ) Destroy( bottomStorage );
			throw;
		}
		finally
		{
			if ( scratch.IsValid ) Destroy( scratch );
			if ( instances.IsValid ) Destroy( instances );
			if ( vertices.IsValid ) Destroy( vertices );
			EndLease();
		}
	}

	ulong RayTracingAddress( BufferHandle buffer )
	{
		var info = new VkBufferDeviceAddressInfo { sType = VkStructureType.BufferDeviceAddressInfo, buffer = Get( buffer ).Buffer };
		var address = Vk.vkGetBufferDeviceAddress( Vk.Device, &info );
		if ( address == 0 ) throw new InvalidOperationException( "A ray query buffer has no device address." );
		return address;
	}

	static VkAccelerationStructureBuildGeometryInfoKHR RayTracingBuildInfo( int type, VkAccelerationStructureGeometryKHR* geometry ) => new()
	{
		sType = VkStructureType.AccelerationStructureBuildGeometryInfoKhr,
		type = type,
		flags = Bindings.Vk.AccelerationStructureBuildPreferFastTrace,
		mode = Bindings.Vk.AccelerationStructureModeBuild,
		geometryCount = 1,
		pGeometries = geometry,
	};

	VkAccelerationStructureBuildSizesInfoKHR RayTracingBuildSizes( VkAccelerationStructureBuildGeometryInfoKHR* info, uint primitiveCount )
	{
		var sizes = new VkAccelerationStructureBuildSizesInfoKHR { sType = VkStructureType.AccelerationStructureBuildSizesInfoKhr };
		Vk.vkGetAccelerationStructureBuildSizesKHR( Vk.Device, Bindings.Vk.AccelerationStructureBuildDevice, info, &primitiveCount, &sizes );
		return sizes;
	}

	ulong CreateAccelerationStructure( int type, ulong size, string name, out BufferHandle storage )
	{
		storage = CreateBufferWithUsage( new BufferInfo { Size = checked((long)size), Memory = MemoryLocation.Device, Name = name }, Bindings.Vk.BufferShaderDeviceAddress | Bindings.Vk.BufferAccelerationStructureStorage, pinned: true );
		var info = new VkAccelerationStructureCreateInfoKHR
		{
			sType = VkStructureType.AccelerationStructureCreateInfoKhr,
			buffer = Get( storage ).Buffer,
			size = size,
			type = type,
		};
		ulong handle;
		Vk.vkCreateAccelerationStructureKHR( Vk.Device, &info, null, &handle ).Check( "vkCreateAccelerationStructureKHR" );
		return handle;
	}

	ulong AllocateRayTracingSceneSet( BindingLayoutHandle layout, ulong top, out ulong pool )
	{
		var type = VkDescriptorType.AccelerationStructureKhr;
		var size = new VkDescriptorPoolSize { type = type, descriptorCount = 1 };
		var poolInfo = new VkDescriptorPoolCreateInfo { sType = VkStructureType.DescriptorPoolCreateInfo, maxSets = 1, poolSizeCount = 1, pPoolSizes = &size };
		ulong descriptorPool;
		Vk.vkCreateDescriptorPool( Vk.Device, &poolInfo, null, &descriptorPool ).Check( "vkCreateDescriptorPool (ray tracing scene)" );
		pool = descriptorPool;
		var setLayout = Get( layout ).SetLayout;
		var allocate = new VkDescriptorSetAllocateInfo { sType = VkStructureType.DescriptorSetAllocateInfo, descriptorPool = pool, descriptorSetCount = 1, pSetLayouts = &setLayout };
		ulong set;
		Vk.vkAllocateDescriptorSets( Vk.Device, &allocate, &set ).Check( "vkAllocateDescriptorSets (ray tracing scene)" );
		var acceleration = new VkWriteDescriptorSetAccelerationStructureKHR { sType = VkStructureType.WriteDescriptorSetAccelerationStructureKhr, accelerationStructureCount = 1, pAccelerationStructures = &top };
		var write = new VkWriteDescriptorSet
		{
			sType = VkStructureType.WriteDescriptorSet,
			pNext = &acceleration,
			dstSet = set,
			dstBinding = ShaderAbi.RayTracingSceneBinding,
			descriptorCount = 1,
			descriptorType = type,
		};
		Vk.vkUpdateDescriptorSets( Vk.Device, 1, &write, 0, null );
		return set;
	}

	internal void RetireRayTracingScene( RayTracingScene scene )
	{
		if ( !TryLease() ) return;
		try
		{
			lock ( rayTracingScenes )
			{
				if ( !rayTracingScenes.Remove( scene ) ) return;
			}
			// The native objects use the two buffers, so put their callback ahead of buffer retirement.
			Defer( () => FreeRayTracingStructures( scene.Pool, scene.Top, scene.Bottom ) );
			Destroy( scene.TopStorage );
			Destroy( scene.BottomStorage );
		}
		finally { EndLease(); }
	}

	void FreeRayTracingStructures( ulong pool, ulong top, ulong bottom )
	{
		if ( pool != 0 ) Vk.vkDestroyDescriptorPool( Vk.Device, pool, null );
		if ( top != 0 ) Vk.vkDestroyAccelerationStructureKHR( Vk.Device, top, null );
		if ( bottom != 0 ) Vk.vkDestroyAccelerationStructureKHR( Vk.Device, bottom, null );
	}

	void DestroyRayTracingScenes()
	{
		lock ( rayTracingScenes )
		{
			foreach ( var scene in rayTracingScenes )
			{
				scene.Invalidate();
				FreeRayTracingStructures( scene.Pool, scene.Top, scene.Bottom );
			}
			rayTracingScenes.Clear();
		}
	}
}
