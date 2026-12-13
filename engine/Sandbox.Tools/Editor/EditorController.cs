namespace Editor;

/// <summary>
/// Controller input for the editor, independent of a project's gameplay bindings.
/// </summary>
public static class EditorController
{
	static bool CanNavigate => EditorMainWindow.Current.IsValid()
		&& EditorPreferences.ControllerNavigation && !Game.IsPlaying && GameMode.PlayWidget is null
		&& Native.QApp.IsApplicationActive();

	/// <summary>
	/// Reads a controller's sticks while its right bumper is held. Positive axes point right and down.
	/// </summary>
	public static bool TryGetSticks( out Vector2 move, out Vector2 look )
	{
		move = default;
		look = default;
		if ( Controller.All.Count == 0 || !CanNavigate ) return false;

		foreach ( var controller in Controller.All )
		{
			if ( !controller.RightBumperDown ) continue;

			move = new( controller.GetAxis( GameControllerAxis.LeftX ), controller.GetAxis( GameControllerAxis.LeftY ) );
			look = new( controller.GetAxis( GameControllerAxis.RightX ), controller.GetAxis( GameControllerAxis.RightY ) );
			if ( move != Vector2.Zero || look != Vector2.Zero ) return true;
		}

		return false;
	}

	internal static void OnButtonPressed( GamepadCode button )
	{
		KeyCode? key = button switch
		{
			GamepadCode.DpadNorth => KeyCode.Up,
			GamepadCode.DpadSouth => KeyCode.Down,
			GamepadCode.DpadWest => KeyCode.Left,
			GamepadCode.DpadEast => KeyCode.Right,
			GamepadCode.A => KeyCode.Return,
			GamepadCode.B => KeyCode.Escape,
			GamepadCode.SwitchLeftBumper => KeyCode.Backtab,
			_ => null
		};

		if ( key is not { } pressed || !CanNavigate || Application.FocusWidget is not { IsValid: true } widget ) return;

		if ( button == GamepadCode.A && widget is Button pushButton )
			pushButton._button.animateClick( 0 );
		else
			widget.PostKeyEvent( pressed );
	}
}
