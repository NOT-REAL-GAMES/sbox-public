using Editor.ModelDoc;
using Sandbox.ModelDoc.Editing;
using System.Globalization;

namespace Editor.MaterialEditor;

/// <summary>
/// A material as the property sheet edits it: one property per feature the shader lists and per variable it has in the
/// material's feature state, grouped as the shader groups them. Values are read from and written straight to the
/// <see cref="MaterialDocument"/>; a variable the material doesn't set shows the shader's default.
/// </summary>
internal sealed class MaterialSerializedObject : SerializedObject
{
	public MaterialDocument Document { get; }
	public MaterialShaderDescription Description { get; }

	/// <summary>The material's file, which decides the shaders it can name.</summary>
	public string MaterialPath { get; }

	/// <summary>A value is about to change: the property being edited.</summary>
	public Action<MaterialProperty> Changing { get; init; }

	/// <summary>A value changed: the property that was edited.</summary>
	public Action<MaterialProperty> Changed { get; init; }

	/// <summary>A value was tried, with no undo step: it's taken back or set for good later.</summary>
	public Action<MaterialProperty> Tried { get; init; }

	/// <summary>The sheet has been rebuilt from another of these: this one's properties edit nothing any more.</summary>
	public bool Retired { get; set; }

	public override string TypeName => "Material";
	public override string TypeTitle => "Material";
	public override IEnumerable<object> Targets => [Document];

	public MaterialSerializedObject( MaterialDocument document, MaterialShaderDescription description, string materialPath = null )
	{
		Document = document;
		Description = description;
		MaterialPath = materialPath;

		// The first variable of a group to give it a sort key names it for the whole group
		var groupOrders = description.Variables
			.Where( x => x.GroupOrder != int.MaxValue )
			.GroupBy( x => x.Group ?? "", StringComparer.OrdinalIgnoreCase )
			.ToDictionary( x => x.Key, x => x.Min( y => y.GroupOrder ), StringComparer.OrdinalIgnoreCase );

		int GroupOrder( string group ) => groupOrders.TryGetValue( group ?? "", out var order ) ? order : int.MaxValue;

		var entries = new List<(string Group, bool IsVariable, int Order, string Name, Func<int, int, MaterialProperty> Create)>();

		foreach ( var feature in description.Features.Where( x => !x.Hidden ) )
			entries.Add( (feature.Group ?? "", false, 0, feature.Name, ( order, groupIndex ) => new MaterialProperty( this, feature, order, groupIndex )) );

		foreach ( var variable in description.Variables )
			entries.Add( (variable.Group ?? "", true, variable.Order, variable.Name, ( order, groupIndex ) => new MaterialProperty( this, variable, order, groupIndex )) );

		var groups = entries
			.GroupBy( x => x.Group, StringComparer.OrdinalIgnoreCase )
			.OrderBy( x => GroupOrder( x.Key ) )
			.ThenBy( x => x.Key, StringComparer.OrdinalIgnoreCase )
			.ToList();

		PropertyList = [new MaterialProperty( this )];
		for ( var groupIndex = 0; groupIndex < groups.Count; groupIndex++ )
		{
			// A group's features lead it, as switches for what follows
			foreach ( var entry in groups[groupIndex].OrderBy( x => x.IsVariable ).ThenBy( x => x.Order ).ThenBy( x => x.Name, StringComparer.Ordinal ) )
				PropertyList.Add( entry.Create( PropertyList.Count, groupIndex + 1 ) );
		}
	}
}

internal sealed class MaterialProperty : SerializedProperty
{
	readonly MaterialSerializedObject _parent;
	readonly Attribute[] _attributes;
	readonly Type _type;

	public MaterialShaderDescription.Feature Feature { get; }
	public MaterialShaderDescription.Variable Variable { get; }

	public override SerializedObject Parent => _parent;
	public override bool IsProperty => true;
	public override string Name { get; }
	public override string DisplayName { get; }
	public override string Description { get; }
	public override string GroupName { get; }
	public override int Order { get; }
	public override Type PropertyType => _type;

	MaterialDocument Document => _parent.Document;

	/// <summary>Whether the material sets this itself, rather than leaving it to the shader's default.</summary>
	public bool IsSet => Document.Has( Name );

	/// <summary>The value as the material writes it; null when it's left to the shader.</summary>
	public string Raw => Document.Get( Name );

	/// <summary>The material's file.</summary>
	public string MaterialPath => _parent.MaterialPath;

	/// <summary>Whether this is still a property of the sheet that's shown.</summary>
	public bool IsCurrent => !_parent.Retired;

	/// <summary>The shader the material names.</summary>
	public bool IsShader => Feature is null && Variable is null;

	/// <summary>The material's shader, ahead of everything the shader describes.</summary>
	public MaterialProperty( MaterialSerializedObject parent )
	{
		_parent = parent;
		Name = "shader";
		DisplayName = "Shader";
		Description = "The shader this material is drawn with. Its features and inputs are listed below.";
		GroupName = "Shader";
		Order = 0;
		_type = typeof( string );

		// Only shaders a material can compile against; any other can still be typed
		var shaders = MaterialShaderList.For( parent.MaterialPath );
		_attributes =
		[
			new GroupAttribute( GroupName ) { Order = 0 },
			new EditorAttribute( "modeldoc.choice" ),
			new ModelDocChoicesAttribute( shaders, true, labels: [.. shaders.Select( MaterialShaderList.Label )] ),
		];
	}

	public MaterialProperty( MaterialSerializedObject parent, MaterialShaderDescription.Feature feature, int order, int groupIndex )
	{
		_parent = parent;
		Feature = feature;
		Name = feature.Name;
		DisplayName = Title( feature.Name );
		Description = feature.Name;
		GroupName = feature.Group ?? "";
		Order = order;

		var attributes = new List<Attribute> { new GroupAttribute( GroupName ) { Order = groupIndex } };
		var isSwitch = feature.Min == 0 && feature.Max == 1 && feature.ValueNames.Count == 0;
		_type = isSwitch ? typeof( bool ) : typeof( int );

		if ( !isSwitch )
		{
			var values = Enumerable.Range( feature.Min, feature.Max - feature.Min + 1 ).ToArray();
			attributes.Add( new EditorAttribute( "modeldoc.choice" ) );
			attributes.Add( new ModelDocChoicesAttribute(
				[.. values.Select( x => x.ToString( CultureInfo.InvariantCulture ) )],
				false,
				labels: [.. values.Select( x => x - feature.Min < feature.ValueNames.Count ? feature.ValueNames[x - feature.Min] : x.ToString( CultureInfo.InvariantCulture ) )] ) );
		}

		_attributes = [.. attributes];
	}

	public MaterialProperty( MaterialSerializedObject parent, MaterialShaderDescription.Variable variable, int order, int groupIndex )
	{
		_parent = parent;
		Variable = variable;
		Name = variable.Name;
		DisplayName = Title( variable.Name );
		Description = variable.Name;
		GroupName = variable.Group ?? "";
		Order = order;

		var attributes = new List<Attribute> { new GroupAttribute( GroupName ) { Order = groupIndex } };

		switch ( variable.Kind )
		{
			case MaterialShaderDescription.VariableKind.Texture:
				// An image's path, or a colour in place of one: the texture control shows either and picks both
				_type = typeof( string );
				attributes.Add( new EditorAttribute( "material.texture" ) );
				break;

			case MaterialShaderDescription.VariableKind.Bool:
				_type = typeof( bool );
				break;

			case MaterialShaderDescription.VariableKind.Int:
				_type = typeof( int );
				if ( variable.HasRange ) attributes.Add( new RangeAttribute( variable.Min.x, variable.Max.x ) );
				break;

			case MaterialShaderDescription.VariableKind.Float:
				_type = typeof( float );
				if ( variable.HasRange ) attributes.Add( new RangeAttribute( variable.Min.x, variable.Max.x ) );
				break;

			case MaterialShaderDescription.VariableKind.Color:
				_type = typeof( Color );
				break;

			default:
				_type = variable.Components switch { 2 => typeof( Vector2 ), 3 => typeof( Vector3 ), _ => typeof( Vector4 ) };
				break;
		}

		_attributes = [.. attributes];
	}

	public override IEnumerable<Attribute> GetAttributes() => _attributes;

	public override bool TryGetAsObject( out SerializedObject obj ) => ModelDocSerializedValue.TryGetStructObject( this, out obj );

	/// <summary>The value as its <see cref="PropertyType"/>: the material's, else the shader's default.</summary>
	object Read()
	{
		if ( IsShader ) return Document.Shader;

		var text = Document.Get( Name );

		if ( Feature is not null )
		{
			var value = int.TryParse( text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number ) ? number : Feature.Min;
			return _type == typeof( bool ) ? value != 0 : value;
		}

		var fallback = Variable.Default;
		var vector = MaterialDocument.IsVector( text ) ? MaterialDocument.ParseVector( text ) : fallback;
		var scalar = MaterialDocument.TryParseFloat( text, out var parsed ) ? parsed : fallback.x;

		switch ( Variable.Kind )
		{
			case MaterialShaderDescription.VariableKind.Texture:
				return string.IsNullOrEmpty( text ) ? (string.IsNullOrEmpty( Variable.DefaultTexture ) ? null : Variable.DefaultTexture) : text;

			case MaterialShaderDescription.VariableKind.Bool:
				return scalar != 0;

			case MaterialShaderDescription.VariableKind.Int:
				return (int)MathF.Round( scalar );

			case MaterialShaderDescription.VariableKind.Float:
				return scalar;

			case MaterialShaderDescription.VariableKind.Color:
				return new Color( vector.x, vector.y, vector.z, Variable.Components >= 4 ? vector.w : 1 );

			default:
				return Variable.Components switch
				{
					2 => new Vector2( vector.x, vector.y ),
					3 => new Vector3( vector.x, vector.y, vector.z ),
					_ => vector,
				};
		}
	}

	/// <summary>A value as the material writes it; null for one it can't hold.</summary>
	string Write( object value )
	{
		if ( IsShader ) return value as string is { Length: > 0 } shader ? shader.Replace( '\\', '/' ) : null;

		if ( Feature is not null )
		{
			return value switch
			{
				bool on => on ? "1" : "0",
				IConvertible number => MaterialDocument.Format( Convert.ToInt32( number, CultureInfo.InvariantCulture ).Clamp( Feature.Min, Feature.Max ) ),
				_ => null,
			};
		}

		switch ( Variable.Kind )
		{
			case MaterialShaderDescription.VariableKind.Texture:
				return value as string ?? "";

			case MaterialShaderDescription.VariableKind.Bool:
				return value is IConvertible flag ? MaterialDocument.Format( Convert.ToBoolean( flag, CultureInfo.InvariantCulture ) ) : null;

			case MaterialShaderDescription.VariableKind.Int:
				return value is IConvertible whole ? MaterialDocument.Format( (int)Math.Round( Convert.ToDouble( whole, CultureInfo.InvariantCulture ) ) ) : null;

			case MaterialShaderDescription.VariableKind.Float:
				return value is IConvertible number ? MaterialDocument.Format( Convert.ToSingle( number, CultureInfo.InvariantCulture ) ) : null;

			case MaterialShaderDescription.VariableKind.Color:
				return value is Color color ? MaterialDocument.FormatColor( color, Variable.Components >= 4 ) : null;

			default:
				return value switch
				{
					Vector2 v => MaterialDocument.Format( new Vector4( v.x, v.y, 0, 0 ), 2 ),
					Vector3 v => MaterialDocument.Format( new Vector4( v.x, v.y, v.z, 0 ), 3 ),
					Vector4 v => MaterialDocument.Format( v, Variable.Components ),
					_ => null,
				};
		}
	}

	public override T GetValue<T>( T defaultValue = default )
	{
		var value = Read();
		if ( value is null ) return defaultValue;
		if ( value is T typed ) return typed;

		try
		{
			if ( typeof( T ) == typeof( string ) ) return (T)(object)Convert.ToString( value, CultureInfo.InvariantCulture );
			return (T)Convert.ChangeType( value, typeof( T ), CultureInfo.InvariantCulture );
		}
		catch ( Exception )
		{
			return defaultValue;
		}
	}

	public override void SetValue<T>( T value )
	{
		object boxed = value;

		// Text typed into a number's entry
		if ( boxed is string text && _type != typeof( string ) && MaterialDocument.TryParseFloat( text, out var number ) ) boxed = number;

		var written = Write( boxed );
		if ( written is null ) return;

		// An input texture with no image is left to the shader
		if ( written.Length == 0 ) written = null;
		if ( Document.Get( Name ) == written ) return;

		// The sheet shows the default for what isn't set: choosing it again writes nothing
		if ( !IsSet && Equals( boxed, Read() ) ) return;

		// A feature at its lowest value isn't written at all
		if ( Feature is not null && written == MaterialDocument.Format( Feature.Min ) && Feature.Min == 0 ) written = null;
		if ( Document.Get( Name ) == written ) return;

		_parent.Changing?.Invoke( this );
		Document.Set( Name, written );
		_parent.Changed?.Invoke( this );
		_parent.NoteChanged( this );
	}

	/// <summary>
	/// Set the value as the material writes it, null leaving it to the shader. Without <paramref name="recordUndo"/> it's
	/// a try (a picker previewing): no undo step, and whoever tried it puts the old value back or sets one for good.
	/// </summary>
	public void SetRaw( string raw, bool recordUndo = true )
	{
		if ( string.IsNullOrEmpty( raw ) ) raw = null;
		if ( !IsCurrent || Document.Get( Name ) == raw ) return;

		if ( recordUndo ) _parent.Changing?.Invoke( this );
		Document.Set( Name, raw );

		if ( recordUndo ) _parent.Changed?.Invoke( this );
		else _parent.Tried?.Invoke( this );

		_parent.NoteChanged( this );
	}

	/// <summary>Leave the value to the shader's default again.</summary>
	public void Reset()
	{
		if ( !IsSet ) return;

		_parent.Changing?.Invoke( this );
		Document.Set( Name, null );
		_parent.Changed?.Invoke( this );
		_parent.NoteChanged( this );
	}

	/// <summary><c>g_flRoughnessScaleFactor</c> as "Roughness Scale Factor", <c>F_ALPHA_TEST</c> as "Alpha Test".</summary>
	static string Title( string name )
	{
		if ( name.StartsWith( "F_", StringComparison.Ordinal ) )
			return CultureInfo.InvariantCulture.TextInfo.ToTitleCase( name[2..].Replace( '_', ' ' ).ToLowerInvariant() );

		// Hungarian prefix: g_fl, g_v, g_b, g_n, g_t
		if ( name.StartsWith( "g_", StringComparison.Ordinal ) )
		{
			var start = 2;
			while ( start < name.Length && char.IsLower( name[start] ) ) start++;
			if ( start < name.Length ) name = name[start..];
		}

		return name.ToTitleCase();
	}
}
