using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;

namespace Sandbox.ModelDoc.Source;

using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;

/// <summary>
/// Writes a tree of <see cref="DmxElement"/> as binary DMX (encoding 9), the form the model compiler reads fastest.
/// An attribute's type comes from its value: int, float, bool, string, <see cref="DmxSceneReader.DmxTime"/>,
/// Vector2, Vector3, Quaternion, an element, or an array of one of those.
/// </summary>
internal static class DmxWriter
{
	public static byte[] Write( DmxElement root, string format, int formatVersion )
	{
		// Elements in the order they're first met, the root first
		var elements = new List<DmxElement>();
		var indices = new Dictionary<DmxElement, int>( ReferenceEqualityComparer.Instance );
		var strings = new List<string>();
		var stringIndices = new Dictionary<string, int>( StringComparer.Ordinal );

		int Str( string text )
		{
			text ??= "";
			if ( !stringIndices.TryGetValue( text, out var index ) )
			{
				index = strings.Count;
				stringIndices[text] = index;
				strings.Add( text );
			}

			return index;
		}

		var queue = new Queue<DmxElement>();
		void Visit( DmxElement element )
		{
			if ( element is null || indices.ContainsKey( element ) )
				return;

			indices[element] = elements.Count;
			elements.Add( element );
			queue.Enqueue( element );
		}

		Visit( root );
		while ( queue.Count > 0 )
		{
			var element = queue.Dequeue();
			Str( element.Type );
			Str( element.Name );
			foreach ( var (name, value) in element.Attributes )
			{
				Str( name );
				switch ( value )
				{
					case DmxElement child: Visit( child ); break;
					case IEnumerable<DmxElement> children:
						foreach ( var child in children ) Visit( child );
						break;
					case string text: Str( text ); break;
				}
			}
		}

		using var stream = new MemoryStream();
		using var writer = new BinaryWriter( stream, Encoding.UTF8 );
		writer.Write( Encoding.ASCII.GetBytes( $"<!-- dmx encoding binary 9 format {format} {formatVersion} -->\n" ) );
		writer.Write( (byte)0 );
		writer.Write( 0 ); // no prefix attributes

		writer.Write( strings.Count );
		foreach ( var text in strings )
			WriteCString( writer, text );

		writer.Write( elements.Count );
		for ( var index = 0; index < elements.Count; index++ )
		{
			writer.Write( Str( elements[index].Type ) );
			writer.Write( Str( elements[index].Name ) );

			// Ids only have to differ within the file; numbering them keeps the same input writing the same bytes
			writer.Write( new Guid( index + 1, 0x424C, 0x454E, 0x44, 0x2E, 0x73, 0x26, 0x62, 0x6F, 0x78, 0x21 ).ToByteArray() );
		}

		const int array = 32;
		foreach ( var element in elements )
		{
			writer.Write( element.Attributes.Count );
			foreach ( var (name, value) in element.Attributes )
			{
				writer.Write( Str( name ) );
				switch ( value )
				{
					case DmxElement child: writer.Write( (byte)1 ); writer.Write( indices[child] ); break;
					case int number: writer.Write( (byte)2 ); writer.Write( number ); break;
					case float number: writer.Write( (byte)3 ); writer.Write( number ); break;
					case bool flag: writer.Write( (byte)4 ); writer.Write( (byte)(flag ? 1 : 0) ); break;
					case string text: writer.Write( (byte)5 ); writer.Write( Str( text ) ); break;
					case DmxSceneReader.DmxTime time: writer.Write( (byte)7 ); writer.Write( Ticks( time ) ); break;
					case Vector2 vector: writer.Write( (byte)9 ); Write( writer, vector ); break;
					case Vector3 vector: writer.Write( (byte)10 ); Write( writer, vector ); break;
					case Quaternion rotation: writer.Write( (byte)13 ); Write( writer, rotation ); break;

					case IReadOnlyCollection<DmxElement> list:
						writer.Write( (byte)(array + 1) );
						writer.Write( list.Count );
						foreach ( var item in list ) writer.Write( item is null ? -1 : indices[item] );
						break;
					case int[] list:
						writer.Write( (byte)(array + 2) );
						writer.Write( list.Length );
						foreach ( var item in list ) writer.Write( item );
						break;
					case float[] list:
						writer.Write( (byte)(array + 3) );
						writer.Write( list.Length );
						foreach ( var item in list ) writer.Write( item );
						break;
					case string[] list:
						writer.Write( (byte)(array + 5) );
						writer.Write( list.Length );
						foreach ( var item in list ) WriteCString( writer, item ); // array strings aren't in the table
						break;
					case DmxSceneReader.DmxTime[] list:
						writer.Write( (byte)(array + 7) );
						writer.Write( list.Length );
						foreach ( var item in list ) writer.Write( Ticks( item ) );
						break;
					case Vector2[] list:
						writer.Write( (byte)(array + 9) );
						writer.Write( list.Length );
						foreach ( var item in list ) Write( writer, item );
						break;
					case Vector3[] list:
						writer.Write( (byte)(array + 10) );
						writer.Write( list.Length );
						foreach ( var item in list ) Write( writer, item );
						break;
					case Quaternion[] list:
						writer.Write( (byte)(array + 13) );
						writer.Write( list.Length );
						foreach ( var item in list ) Write( writer, item );
						break;

					case null: writer.Write( (byte)1 ); writer.Write( -1 ); break;
					default: throw new InvalidOperationException( $"DMX attribute '{name}' holds a {value.GetType().Name}, which can't be written." );
				}
			}
		}

		writer.Flush();
		return stream.ToArray();
	}

	private static int Ticks( DmxSceneReader.DmxTime time ) => (int)Math.Round( time.Seconds * 10000.0 );

	private static void Write( BinaryWriter writer, Vector2 v ) { writer.Write( v.X ); writer.Write( v.Y ); }
	private static void Write( BinaryWriter writer, Vector3 v ) { writer.Write( v.X ); writer.Write( v.Y ); writer.Write( v.Z ); }
	private static void Write( BinaryWriter writer, Quaternion q ) { writer.Write( q.X ); writer.Write( q.Y ); writer.Write( q.Z ); writer.Write( q.W ); }

	private static void WriteCString( BinaryWriter writer, string text )
	{
		writer.Write( Encoding.UTF8.GetBytes( text ?? "" ) );
		writer.Write( (byte)0 );
	}
}
