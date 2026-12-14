using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Sandbox.ModelDoc.Source.Blend;

/// <summary>
/// A Blender file read through the description of its own structures that every .blend carries (SDNA), so a field
/// is found by name whatever version of Blender wrote the file and wherever that version put it.
/// </summary>
internal sealed class BlendFile
{
	public byte[] Data { get; private set; }
	public int PointerSize { get; private set; }

	/// <summary>Blender's version as the header gives it: 405 for 4.5, 504 for 5.4.</summary>
	public int Version { get; private set; }

	public List<BlendBlock> Blocks { get; } = new();
	public List<BlendStruct> Structs { get; } = new();

	private readonly Dictionary<string, BlendStruct> _structsByName = new( StringComparer.Ordinal );
	private readonly Dictionary<string, int> _typeSizes = new( StringComparer.Ordinal );

	// A block's old address is only unique among the blocks of the datablock (ID) that owns it, so data blocks are
	// looked up within their owner first.
	private readonly List<Dictionary<ulong, BlendBlock>> _groups = new();
	private readonly Dictionary<ulong, BlendBlock> _ids = new();
	private readonly Dictionary<ulong, BlendBlock> _anyData = new();

	public static bool IsBlend( byte[] data ) =>
		data.Length > 12 && (HasMagic( data, "BLENDER" ) || IsZstd( data ) || IsGzip( data ));

	public static BlendFile Read( byte[] data )
	{
		if ( IsZstd( data ) )
			data = Unzstd( data );
		else if ( IsGzip( data ) )
			data = Gunzip( data );

		if ( !HasMagic( data, "BLENDER" ) )
			throw new InvalidDataException( "Not a Blender file." );

		var file = new BlendFile { Data = data };
		file.Parse();
		return file;
	}

	private static bool HasMagic( byte[] data, string magic )
	{
		for ( var index = 0; index < magic.Length; index++ )
		{
			if ( data[index] != magic[index] )
				return false;
		}

		return true;
	}

	private static bool IsZstd( byte[] data ) => data[0] == 0x28 && data[1] == 0xB5 && data[2] == 0x2F && data[3] == 0xFD;
	private static bool IsGzip( byte[] data ) => data[0] == 0x1F && data[1] == 0x8B;

	private static byte[] Unzstd( byte[] data )
	{
		// Blender writes many frames and a seek table in a skippable one; the stream reads through them all
		using var input = new MemoryStream( data );
		using var stream = new ZstdSharp.DecompressionStream( input );
		using var output = new MemoryStream( data.Length * 3 );
		stream.CopyTo( output );
		return output.ToArray();
	}

	private static byte[] Gunzip( byte[] data )
	{
		using var input = new MemoryStream( data );
		using var stream = new GZipStream( input, CompressionMode.Decompress );
		using var output = new MemoryStream( data.Length * 3 );
		stream.CopyTo( output );
		return output.ToArray();
	}

	private void Parse()
	{
		var data = Data;
		int position;
		bool largeHeads;

		// "BLENDER17-01v0504": header size, pointer size, format version, endianness, Blender version (5.0 and later)
		// "BLENDER-v405": pointer size ('_' 4 bytes, '-' 8), endianness ('v' little), version
		if ( data[7] == '1' && data[8] == '7' )
		{
			if ( data[12] != 'v' )
				throw new InvalidDataException( "Big-endian Blender files can't be read." );

			PointerSize = 8;
			Version = int.Parse( Encoding.ASCII.GetString( data, 13, 4 ) );
			largeHeads = true;
			position = 17;
		}
		else
		{
			if ( data[8] != 'v' )
				throw new InvalidDataException( "Big-endian Blender files can't be read." );

			PointerSize = data[7] == '_' ? 4 : 8;
			Version = int.Parse( Encoding.ASCII.GetString( data, 9, 3 ) );
			largeHeads = false;
			position = 12;
		}

		Dictionary<ulong, BlendBlock> group = null;
		BlendBlock dna = null;
		var headSize = largeHeads ? 32 : PointerSize == 8 ? 24 : 20;

		while ( position + headSize <= data.Length )
		{
			var block = new BlendBlock { Code = Code( data, position ) };
			if ( largeHeads )
			{
				block.SdnaIndex = BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( position + 4 ) );
				block.OldAddress = BinaryPrimitives.ReadUInt64LittleEndian( data.AsSpan( position + 8 ) );
				block.Length = checked((int)BinaryPrimitives.ReadInt64LittleEndian( data.AsSpan( position + 16 ) ));
				block.Count = checked((int)BinaryPrimitives.ReadInt64LittleEndian( data.AsSpan( position + 24 ) ));
			}
			else
			{
				block.Length = BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( position + 4 ) );
				block.OldAddress = PointerSize == 8
					? BinaryPrimitives.ReadUInt64LittleEndian( data.AsSpan( position + 8 ) )
					: BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( position + 8 ) );
				block.SdnaIndex = BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( position + 8 + PointerSize ) );
				block.Count = BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( position + 12 + PointerSize ) );
			}

			block.Offset = position + headSize;
			if ( block.Code == "ENDB" )
				break;

			if ( block.Length < 0 || block.Offset + (long)block.Length > data.Length )
				throw new InvalidDataException( "The Blender file is truncated." );

			if ( block.Code == "DNA1" )
			{
				dna = block;
			}
			else if ( block.Code == "DATA" && group is not null )
			{
				group[block.OldAddress] = block;
				_anyData.TryAdd( block.OldAddress, block );
			}
			else
			{
				group = new Dictionary<ulong, BlendBlock>();
				_groups.Add( group );
				_ids[block.OldAddress] = block;
			}

			block.Group = _groups.Count - 1;
			Blocks.Add( block );
			position = block.Offset + block.Length;
		}

		if ( dna is null )
			throw new InvalidDataException( "The Blender file has no structure description (DNA1)." );

		ParseDna( dna );
	}

	private static string Code( byte[] data, int position )
	{
		var length = 0;
		while ( length < 4 && data[position + length] != 0 )
			length++;

		return Encoding.ASCII.GetString( data, position, length );
	}

	private void ParseDna( BlendBlock block )
	{
		var data = Data;
		var start = block.Offset;
		var position = start;

		void Expect( string tag )
		{
			position = start + ((position - start + 3) & ~3);
			if ( Encoding.ASCII.GetString( data, position, 4 ) != tag )
				throw new InvalidDataException( $"The Blender file's structure description is damaged (expected {tag})." );

			position += 4;
		}

		string[] Strings()
		{
			var count = BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( position ) );
			position += 4;
			var strings = new string[count];
			for ( var index = 0; index < count; index++ )
			{
				var end = Array.IndexOf( data, (byte)0, position );
				strings[index] = Encoding.ASCII.GetString( data, position, end - position );
				position = end + 1;
			}

			return strings;
		}

		if ( Encoding.ASCII.GetString( data, position, 4 ) != "SDNA" )
			throw new InvalidDataException( "The Blender file's structure description is damaged." );

		position += 4;
		Expect( "NAME" );
		var names = Strings();
		Expect( "TYPE" );
		var types = Strings();
		Expect( "TLEN" );
		var sizes = new int[types.Length];
		for ( var index = 0; index < types.Length; index++ )
		{
			sizes[index] = BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( position ) );
			position += 2;
			_typeSizes[types[index]] = sizes[index];
		}

		Expect( "STRC" );
		var structCount = BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( position ) );
		position += 4;

		var pending = new List<(BlendStruct Struct, List<(string Type, string Name)> Fields)>();
		for ( var index = 0; index < structCount; index++ )
		{
			var type = BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( position ) );
			var fieldCount = BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( position + 2 ) );
			position += 4;

			var definition = new BlendStruct { Name = types[type], Size = sizes[type] };
			var fields = new List<(string, string)>( fieldCount );
			for ( var field = 0; field < fieldCount; field++ )
			{
				fields.Add( (types[BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( position ) )],
					names[BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( position + 2 ) )]) );
				position += 4;
			}

			Structs.Add( definition );
			_structsByName[definition.Name] = definition;
			pending.Add( (definition, fields) );
		}

		foreach ( var (definition, fields) in pending )
		{
			var offset = 0;
			foreach ( var (type, name) in fields )
			{
				// "*next", "mat[4][4]", "(*func)()", "**mat"
				var isPointer = name[0] == '*' || name[0] == '(';
				var count = 1;
				var dimensions = 0;
				var nameStart = 0;
				while ( nameStart < name.Length && (name[nameStart] == '*' || name[nameStart] == '(') )
					nameStart++;

				var nameEnd = nameStart;
				while ( nameEnd < name.Length && (char.IsLetterOrDigit( name[nameEnd] ) || name[nameEnd] == '_') )
					nameEnd++;

				var lastLength = 1;
				for ( var bracket = name.IndexOf( '[', nameEnd ); bracket >= 0; bracket = name.IndexOf( '[', bracket + 1 ) )
				{
					var close = name.IndexOf( ']', bracket );
					lastLength = int.Parse( name.AsSpan( bracket + 1, close - bracket - 1 ) );
					count *= lastLength;
					dimensions++;
				}

				var elementSize = isPointer ? PointerSize : _typeSizes.GetValueOrDefault( type );
				var field = new BlendField
				{
					Name = name[nameStart..nameEnd],
					TypeName = type,
					Offset = offset,
					ElementSize = elementSize,
					Count = count,
					LastDimension = dimensions > 0 ? lastLength : 0,
					PointerDepth = isPointer ? Math.Max( 1, nameStart ) : 0,
					Struct = isPointer ? null : _structsByName.GetValueOrDefault( type ),
				};

				definition.Fields[field.Name] = field;
				offset += elementSize * count;
			}
		}
	}

	public BlendStruct Struct( string name ) => _structsByName.GetValueOrDefault( name );
	public int TypeSize( string name ) => _typeSizes.GetValueOrDefault( name );

	/// <summary>The structure a block holds. Raw arrays (floats, ints) are written as structure 0.</summary>
	public BlendStruct StructOf( BlendBlock block ) =>
		block.SdnaIndex > 0 && block.SdnaIndex < Structs.Count ? Structs[block.SdnaIndex] : null;

	/// <summary>The block an address pointed at when the file was saved, seen from a block of datablock <paramref name="group"/>.</summary>
	public BlendBlock Find( ulong address, int group )
	{
		if ( address == 0 )
			return null;

		if ( group >= 0 && group < _groups.Count && _groups[group].TryGetValue( address, out var owned ) )
			return owned;

		if ( _ids.TryGetValue( address, out var id ) )
			return id;

		return _anyData.GetValueOrDefault( address );
	}

	/// <summary>Every datablock with this code: "OB" objects, "ME" meshes, "MA" materials...</summary>
	public IEnumerable<BlendRef> Datablocks( string code )
	{
		foreach ( var block in Blocks )
		{
			if ( block.Code == code && StructOf( block ) is { } type )
				yield return new BlendRef( this, block.Offset, type, block.Group );
		}
	}

	public BlendRef RefTo( BlendBlock block, BlendStruct fallback = null )
	{
		if ( block is null )
			return default;

		var type = StructOf( block ) ?? fallback;
		return type is null ? default : new BlendRef( this, block.Offset, type, block.Group, block );
	}
}

internal sealed class BlendBlock
{
	public string Code;
	public int SdnaIndex;
	public ulong OldAddress;
	public int Offset;
	public int Length;
	public int Count;
	public int Group;
}

internal sealed class BlendStruct
{
	public string Name;
	public int Size;
	public readonly Dictionary<string, BlendField> Fields = new( StringComparer.Ordinal );
	public override string ToString() => Name;
}

internal sealed class BlendField
{
	public string Name;
	public string TypeName;
	public int Offset;
	public int ElementSize;
	public int Count;
	public int LastDimension;
	public int PointerDepth;
	public BlendStruct Struct;
}

/// <summary>A structure somewhere in the file. Fields are read by name ("id.name", "loc"); a missing one reads as zero.</summary>
internal readonly struct BlendRef
{
	public readonly BlendFile File;
	public readonly int Offset;
	public readonly BlendStruct Type;
	public readonly int Group;
	public readonly BlendBlock Block;

	public BlendRef( BlendFile file, int offset, BlendStruct type, int group, BlendBlock block = null )
	{
		File = file;
		Offset = offset;
		Type = type;
		Group = group;
		Block = block;
	}

	public bool IsNull => File is null;
	public bool IsValid => File is not null;
	public ulong Identity => (ulong)Offset;

	private bool Resolve( string path, out BlendField field, out int offset )
	{
		field = null;
		offset = Offset;
		var type = Type;
		if ( type is null )
			return false;

		var start = 0;
		while ( true )
		{
			var dot = path.IndexOf( '.', start );
			var name = dot < 0 ? (start == 0 ? path : path[start..]) : path[start..dot];
			if ( !type.Fields.TryGetValue( name, out field ) )
				return false;

			offset += field.Offset;
			if ( dot < 0 )
				return true;

			type = field.Struct;
			if ( type is null )
				return false;

			start = dot + 1;
		}
	}

	public bool Has( string path ) => Resolve( path, out _, out _ );

	private static double Number( byte[] data, int offset, BlendField field )
	{
		var span = data.AsSpan( offset );
		if ( field.PointerDepth > 0 )
			return field.ElementSize == 8 ? BinaryPrimitives.ReadUInt64LittleEndian( span ) : BinaryPrimitives.ReadUInt32LittleEndian( span );

		switch ( field.TypeName )
		{
			case "float": return BinaryPrimitives.ReadSingleLittleEndian( span );
			case "double": return BinaryPrimitives.ReadDoubleLittleEndian( span );
			case "char": case "uchar": case "uint8_t": case "bool": return data[offset];
			case "int8_t": return (sbyte)data[offset];
			case "short": case "int16_t": return BinaryPrimitives.ReadInt16LittleEndian( span );
			case "ushort": case "uint16_t": return BinaryPrimitives.ReadUInt16LittleEndian( span );
			case "int": case "int32_t": case "long": return BinaryPrimitives.ReadInt32LittleEndian( span );
			case "uint": case "uint32_t": case "ulong": return BinaryPrimitives.ReadUInt32LittleEndian( span );
			case "int64_t": return BinaryPrimitives.ReadInt64LittleEndian( span );
			case "uint64_t": return BinaryPrimitives.ReadUInt64LittleEndian( span );
			default:
				return field.ElementSize switch
				{
					1 => data[offset],
					2 => BinaryPrimitives.ReadInt16LittleEndian( span ),
					4 => BinaryPrimitives.ReadInt32LittleEndian( span ),
					_ => 0
				};
		}
	}

	public int Int( string path, int fallback = 0 ) =>
		Resolve( path, out var field, out var offset ) ? (int)Number( File.Data, offset, field ) : fallback;

	public float Float( string path, float fallback = 0 ) =>
		Resolve( path, out var field, out var offset ) ? (float)Number( File.Data, offset, field ) : fallback;

	/// <summary>The first of these fields the structure has: fields get renamed between versions.</summary>
	public string FirstField( params string[] paths )
	{
		foreach ( var path in paths )
		{
			if ( Has( path ) )
				return path;
		}

		return null;
	}

	public float[] Floats( string path )
	{
		if ( !Resolve( path, out var field, out var offset ) )
			return [];

		var values = new float[field.Count];
		for ( var index = 0; index < values.Length; index++ )
			values[index] = (float)Number( File.Data, offset + index * field.ElementSize, field );

		return values;
	}

	public int[] Ints( string path )
	{
		if ( !Resolve( path, out var field, out var offset ) )
			return [];

		var values = new int[field.Count];
		for ( var index = 0; index < values.Length; index++ )
			values[index] = (int)Number( File.Data, offset + index * field.ElementSize, field );

		return values;
	}

	/// <summary>A character array held in the structure.</summary>
	public string String( string path )
	{
		if ( !Resolve( path, out var field, out var offset ) )
			return "";

		if ( field.PointerDepth > 0 )
			return PointedString( path );

		var length = 0;
		while ( length < field.Count && File.Data[offset + length] != 0 )
			length++;

		return Encoding.UTF8.GetString( File.Data, offset, length );
	}

	/// <summary>A datablock's name without the two letters that say what kind it is ("MECube" is "Cube").</summary>
	public string IdName
	{
		get
		{
			var name = String( "id.name" );
			return name.Length > 2 ? name[2..] : name;
		}
	}

	public ulong Pointer( string path ) =>
		Resolve( path, out var field, out var offset ) && field.PointerDepth > 0
			? (field.ElementSize == 8 ? BinaryPrimitives.ReadUInt64LittleEndian( File.Data.AsSpan( offset ) ) : BinaryPrimitives.ReadUInt32LittleEndian( File.Data.AsSpan( offset ) ))
			: 0;

	/// <summary>The block a pointer field leads to, or null.</summary>
	public BlendBlock Target( string path ) => File?.Find( Pointer( path ), Group );

	/// <summary>The structure a pointer field leads to. Its type is the one the block was written as, else the field's.</summary>
	public BlendRef Ref( string path )
	{
		if ( !Resolve( path, out var field, out var offset ) || field.PointerDepth == 0 )
			return default;

		var address = field.ElementSize == 8 ? BinaryPrimitives.ReadUInt64LittleEndian( File.Data.AsSpan( offset ) ) : BinaryPrimitives.ReadUInt32LittleEndian( File.Data.AsSpan( offset ) );
		return File.RefTo( File.Find( address, Group ), File.Struct( field.TypeName ) );
	}

	/// <summary>A structure held inside this one.</summary>
	public BlendRef Sub( string path ) =>
		Resolve( path, out var field, out var offset ) && field.Struct is not null && field.PointerDepth == 0
			? new BlendRef( File, offset, field.Struct, Group )
			: default;

	/// <summary>How many of this structure its block holds.</summary>
	public int BlockCount => Block is null || Type is null || Type.Size == 0 ? 1 : Math.Max( Block.Count, Block.Length / Type.Size );

	/// <summary>The structure <paramref name="index"/> places further along, for a block that holds an array of them.</summary>
	public BlendRef At( int index ) => new( File, Offset + index * Type.Size, Type, Group );

	/// <summary>A ListBase's elements: each is a block of its own, linked through its first pointer.</summary>
	public IEnumerable<BlendRef> List( string path )
	{
		if ( !Resolve( path, out var field, out var offset ) )
			yield break;

		var file = File;
		var group = Group;
		var address = file.PointerSize == 8 ? BinaryPrimitives.ReadUInt64LittleEndian( file.Data.AsSpan( offset ) ) : BinaryPrimitives.ReadUInt32LittleEndian( file.Data.AsSpan( offset ) );
		var guard = 0;
		while ( address != 0 && guard++ < 1 << 20 )
		{
			var block = file.Find( address, group );
			if ( block is null )
				yield break;

			var item = file.RefTo( block );
			if ( item.IsNull )
				yield break;

			yield return item;

			// Every list element starts with its next pointer
			address = file.PointerSize == 8 ? BinaryPrimitives.ReadUInt64LittleEndian( file.Data.AsSpan( block.Offset ) ) : BinaryPrimitives.ReadUInt32LittleEndian( file.Data.AsSpan( block.Offset ) );
		}
	}

	/// <summary>The raw bytes a pointer field leads to (an array of floats, ints...). Empty when there are none.</summary>
	public ReadOnlySpan<byte> Bytes( string path )
	{
		var block = Target( path );
		return block is null ? default : File.Data.AsSpan( block.Offset, block.Length );
	}

	/// <summary>Text a pointer field leads to.</summary>
	public string PointedString( string path )
	{
		var bytes = Bytes( path );
		var end = bytes.IndexOf( (byte)0 );
		return Encoding.UTF8.GetString( end < 0 ? bytes : bytes[..end] );
	}

	/// <summary>An array of pointers a pointer field leads to (Mesh.mat, Object.mat), each followed to its structure.</summary>
	public List<BlendRef> PointerArray( string path, int count )
	{
		var result = new List<BlendRef>();
		var block = Target( path );
		if ( block is null )
			return result;

		count = Math.Min( count, block.Length / File.PointerSize );
		for ( var index = 0; index < count; index++ )
		{
			var span = File.Data.AsSpan( block.Offset + index * File.PointerSize );
			var address = File.PointerSize == 8 ? BinaryPrimitives.ReadUInt64LittleEndian( span ) : BinaryPrimitives.ReadUInt32LittleEndian( span );
			result.Add( File.RefTo( File.Find( address, Group ) ) );
		}

		return result;
	}
}
