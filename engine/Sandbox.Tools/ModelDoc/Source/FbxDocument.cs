using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace Sandbox.ModelDoc.Source;

/// <summary>A node of an FBX file, the same for the binary and the ASCII encodings.</summary>
internal sealed class FbxNode
{
	public string Name;
	public readonly List<object> Properties = new();
	public readonly List<FbxNode> Children = new();

	public FbxNode Child( string name )
	{
		foreach ( var child in Children )
		{
			if ( child.Name == name )
				return child;
		}

		return null;
	}

	public IEnumerable<FbxNode> ChildrenNamed( string name )
	{
		foreach ( var child in Children )
		{
			if ( child.Name == name )
				yield return child;
		}
	}

	public object Property( int index ) => index < Properties.Count ? Properties[index] : null;

	public long Long( int index ) => Property( index ) switch
	{
		long l => l,
		int i => i,
		short s => s,
		double d => (long)d,
		float f => (long)f,
		string str when long.TryParse( str, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed ) => parsed,
		_ => 0
	};

	public double Double( int index ) => Property( index ) switch
	{
		double d => d,
		float f => f,
		long l => l,
		int i => i,
		short s => s,
		bool b => b ? 1 : 0,
		_ => 0
	};

	public string String( int index ) => Property( index ) as string ?? "";

	/// <summary>The values of an array child such as Vertices, as doubles.</summary>
	public double[] Doubles( string child ) => Child( child ) is { } node
		? node.Property( 0 ) is double[] or long[] ? FbxDocument.ToDoubles( node.Property( 0 ) ) : node.Properties.Select( Convert.ToDouble ).ToArray()
		: [];

	/// <summary>The values of an array child such as PolygonVertexIndex, as integers.</summary>
	public long[] Longs( string child ) => Child( child ) is { } node
		? node.Property( 0 ) is double[] or long[] ? FbxDocument.ToLongs( node.Property( 0 ) ) : node.Properties.Select( Convert.ToInt64 ).ToArray()
		: [];
}

/// <summary>
/// Reads the node tree of an FBX file. Binary files from version 7.0 on and ASCII files of any 6.x/7.x version are read;
/// what the nodes mean is left to <see cref="FbxSceneReader"/>.
/// </summary>
internal static class FbxDocument
{
	private static readonly byte[] s_binaryMagic = Encoding.ASCII.GetBytes( "Kaydara FBX Binary  \0" );

	public static bool IsFbx( byte[] data )
	{
		if ( IsBinary( data ) )
			return true;

		var head = Encoding.ASCII.GetString( data, 0, Math.Min( data.Length, 2048 ) );
		return head.Contains( "FBXHeaderExtension", StringComparison.Ordinal ) || head.Contains( "; FBX", StringComparison.Ordinal );
	}

	private static bool IsBinary( byte[] data )
	{
		if ( data.Length < 27 )
			return false;

		return data.AsSpan( 0, s_binaryMagic.Length ).SequenceEqual( s_binaryMagic );
	}

	/// <summary>Returns a synthetic root whose children are the file's top-level nodes.</summary>
	public static FbxNode Parse( byte[] data )
	{
		return IsBinary( data ) ? ParseBinary( data ) : new AsciiParser( Encoding.UTF8.GetString( data ) ).Parse();
	}

	private static FbxNode ParseBinary( byte[] data )
	{
		var version = BitConverter.ToUInt32( data, 23 );
		var wide = version >= 7500;
		var root = new FbxNode { Name = "" };
		var offset = 27;

		while ( offset < data.Length )
		{
			var node = ReadBinaryNode( data, ref offset, wide );
			if ( node is null )
				break;

			root.Children.Add( node );
		}

		return root;
	}

	private static FbxNode ReadBinaryNode( byte[] data, ref int offset, bool wide )
	{
		var headerSize = wide ? 25 : 13;
		if ( offset + headerSize > data.Length )
			return null;

		long endOffset, propertyCount;
		if ( wide )
		{
			endOffset = (long)BitConverter.ToUInt64( data, offset );
			propertyCount = (long)BitConverter.ToUInt64( data, offset + 8 );
			offset += 24;
		}
		else
		{
			endOffset = BitConverter.ToUInt32( data, offset );
			propertyCount = BitConverter.ToUInt32( data, offset + 4 );
			offset += 12;
		}

		var nameLength = data[offset++];

		// A record of zeroes ends a list of nodes
		if ( endOffset == 0 )
			return null;

		if ( endOffset > data.Length )
			throw new InvalidDataException( "FBX node runs past the end of the file." );

		var node = new FbxNode { Name = Encoding.ASCII.GetString( data, offset, nameLength ) };
		offset += nameLength;

		for ( var index = 0; index < propertyCount; index++ )
			node.Properties.Add( ReadBinaryProperty( data, ref offset ) );

		while ( offset < endOffset )
		{
			var child = ReadBinaryNode( data, ref offset, wide );
			if ( child is null )
				break;

			node.Children.Add( child );
		}

		offset = (int)endOffset;
		return node;
	}

	private static object ReadBinaryProperty( byte[] data, ref int offset )
	{
		var type = (char)data[offset++];
		switch ( type )
		{
			case 'Y': offset += 2; return (long)BitConverter.ToInt16( data, offset - 2 );
			case 'C': offset += 1; return data[offset - 1] != 0;
			case 'I': offset += 4; return (long)BitConverter.ToInt32( data, offset - 4 );
			case 'F': offset += 4; return (double)BitConverter.ToSingle( data, offset - 4 );
			case 'D': offset += 8; return BitConverter.ToDouble( data, offset - 8 );
			case 'L': offset += 8; return BitConverter.ToInt64( data, offset - 8 );
			case 'S':
			case 'R':
			{
				var length = (int)BitConverter.ToUInt32( data, offset );
				offset += 4;
				var start = offset;
				offset += length;
				if ( type == 'R' )
					return data.AsSpan( start, length ).ToArray();

				return Encoding.UTF8.GetString( data, start, length );
			}
			case 'f':
			case 'd':
			case 'l':
			case 'i':
			case 'b':
				return ReadBinaryArray( type, data, ref offset );
			default:
				throw new InvalidDataException( $"Unknown FBX property type '{type}'." );
		}
	}

	private static object ReadBinaryArray( char type, byte[] data, ref int offset )
	{
		var count = (int)BitConverter.ToUInt32( data, offset );
		var encoding = BitConverter.ToUInt32( data, offset + 4 );
		var compressedLength = (int)BitConverter.ToUInt32( data, offset + 8 );
		offset += 12;

		var elementSize = type switch { 'd' or 'l' => 8, 'b' => 1, _ => 4 };
		byte[] raw;
		if ( encoding == 1 )
		{
			raw = new byte[count * elementSize];
			using var input = new MemoryStream( data, offset, compressedLength );
			using var zlib = new ZLibStream( input, CompressionMode.Decompress );
			zlib.ReadExactly( raw );
		}
		else
		{
			raw = data.AsSpan( offset, count * elementSize ).ToArray();
		}

		offset += compressedLength;

		switch ( type )
		{
			case 'f':
			{
				var values = new double[count];
				for ( var i = 0; i < count; i++ ) values[i] = BitConverter.ToSingle( raw, i * 4 );
				return values;
			}
			case 'd':
			{
				var values = new double[count];
				Buffer.BlockCopy( raw, 0, values, 0, raw.Length );
				return values;
			}
			case 'l':
			{
				var values = new long[count];
				Buffer.BlockCopy( raw, 0, values, 0, raw.Length );
				return values;
			}
			case 'i':
			{
				var values = new long[count];
				for ( var i = 0; i < count; i++ ) values[i] = BitConverter.ToInt32( raw, i * 4 );
				return values;
			}
			default:
			{
				var values = new long[count];
				for ( var i = 0; i < count; i++ ) values[i] = raw[i];
				return values;
			}
		}
	}

	public static double[] ToDoubles( object value ) => value switch
	{
		double[] d => d,
		long[] l => Array.ConvertAll( l, x => (double)x ),
		_ => []
	};

	public static long[] ToLongs( object value ) => value switch
	{
		long[] l => l,
		double[] d => Array.ConvertAll( d, x => (long)x ),
		_ => []
	};

	private sealed class AsciiParser
	{
		private readonly string _text;
		private int _position;

		public AsciiParser( string text ) => _text = text;

		public FbxNode Parse()
		{
			var root = new FbxNode { Name = "" };
			ParseChildren( root, topLevel: true );
			return root;
		}

		private void ParseChildren( FbxNode parent, bool topLevel )
		{
			while ( true )
			{
				SkipWhitespace();
				if ( _position >= _text.Length )
					return;

				if ( _text[_position] == '}' )
				{
					if ( topLevel )
						throw new InvalidDataException( "Unbalanced '}' in ASCII FBX." );

					_position++;
					return;
				}

				var name = ReadIdentifier();
				SkipWhitespace();
				if ( _position >= _text.Length || _text[_position] != ':' )
					throw new InvalidDataException( $"Expected ':' after '{name}' in ASCII FBX." );

				_position++;
				parent.Children.Add( ParseNodeBody( name ) );
			}
		}

		private FbxNode ParseNodeBody( string name )
		{
			var node = new FbxNode { Name = name };

			while ( true )
			{
				SkipInlineWhitespace();
				if ( _position >= _text.Length )
					return node;

				var c = _text[_position];
				if ( c == '\n' || c == '\r' )
				{
					// A value list can wrap onto the next line, after a trailing comma or before a leading one (FBX 6)
					if ( node.Properties.Count > 0 && (_lastWasComma || NextLineContinues()) )
					{
						SkipWhitespace();
						continue;
					}

					return node;
				}

				if ( c == ',' )
				{
					_position++;
					_lastWasComma = true;
					continue;
				}

				if ( c == '{' )
				{
					_position++;
					ParseChildren( node, topLevel: false );
					ConvertArray( node );
					return node;
				}

				if ( c == '}' )
					return node;

				_lastWasComma = false;
				node.Properties.Add( ReadValue() );
			}
		}

		private bool _lastWasComma;

		private bool NextLineContinues()
		{
			var index = _position;
			while ( index < _text.Length && char.IsWhiteSpace( _text[index] ) )
				index++;

			return index < _text.Length && _text[index] == ',';
		}

		// "Vertices: *12 { a: ... }" keeps its values in an "a" child; move them up as one array property
		private static void ConvertArray( FbxNode node )
		{
			if ( node.Properties.Count != 1 || node.Properties[0] is not string count || !count.StartsWith( '*' ) )
				return;

			var values = node.Child( "a" );
			node.Properties.Clear();
			node.Children.Clear();
			if ( values is null )
			{
				node.Properties.Add( Array.Empty<double>() );
				return;
			}

			var allIntegers = true;
			foreach ( var value in values.Properties )
			{
				if ( value is not long )
				{
					allIntegers = false;
					break;
				}
			}

			if ( allIntegers )
			{
				var longs = new long[values.Properties.Count];
				for ( var i = 0; i < longs.Length; i++ ) longs[i] = (long)values.Properties[i];
				node.Properties.Add( longs );
			}
			else
			{
				var doubles = new double[values.Properties.Count];
				for ( var i = 0; i < doubles.Length; i++ ) doubles[i] = Convert.ToDouble( values.Properties[i], CultureInfo.InvariantCulture );
				node.Properties.Add( doubles );
			}
		}

		private object ReadValue()
		{
			var c = _text[_position];
			if ( c == '"' )
			{
				var end = _text.IndexOf( '"', _position + 1 );
				if ( end < 0 )
					throw new InvalidDataException( "Unterminated string in ASCII FBX." );

				var value = _text.Substring( _position + 1, end - _position - 1 );
				_position = end + 1;
				return value;
			}

			var start = _position;
			while ( _position < _text.Length )
			{
				c = _text[_position];
				if ( c == ',' || c == '{' || c == '}' || c == '\n' || c == '\r' || c == ' ' || c == '\t' || c == ';' )
					break;

				_position++;
			}

			var token = _text.Substring( start, _position - start );
			if ( long.TryParse( token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer ) )
				return integer;

			if ( double.TryParse( token, NumberStyles.Float, CultureInfo.InvariantCulture, out var number ) )
				return number;

			// Bare words: "*12" array counts, "T"/"Y" flags
			return token;
		}

		private string ReadIdentifier()
		{
			var start = _position;
			while ( _position < _text.Length && (char.IsLetterOrDigit( _text[_position] ) || _text[_position] == '_' || _text[_position] == '|') )
				_position++;

			if ( _position == start )
				throw new InvalidDataException( $"Unexpected '{_text[_position]}' in ASCII FBX." );

			return _text.Substring( start, _position - start );
		}

		private void SkipInlineWhitespace()
		{
			while ( _position < _text.Length )
			{
				var c = _text[_position];
				if ( c == ';' )
				{
					SkipComment();
					continue;
				}

				if ( c != ' ' && c != '\t' )
					return;

				_position++;
			}
		}

		private void SkipWhitespace()
		{
			while ( _position < _text.Length )
			{
				var c = _text[_position];
				if ( c == ';' )
				{
					SkipComment();
					continue;
				}

				if ( !char.IsWhiteSpace( c ) )
					return;

				_position++;
			}
		}

		private void SkipComment()
		{
			while ( _position < _text.Length && _text[_position] != '\n' )
				_position++;
		}
	}
}
