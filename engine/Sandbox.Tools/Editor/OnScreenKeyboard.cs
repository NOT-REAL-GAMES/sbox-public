using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Editor;

internal static class OnScreenKeyboard
{
	internal const string MenuText = "Show On-Screen Keyboard";

	internal static bool CanUse( Widget input ) => OperatingSystem.IsLinux()
		&& input is { IsValid: true, Enabled: true, Visible: true, ReadOnly: false }
		&& (input is not TextEdit text || text.Editable)
		&& (input is not ComboBox combo || combo.Editable);

	internal static void AddOption( Menu menu, Widget input )
	{
		if ( CanUse( input ) )
			menu.AddOption( MenuText, "keyboard", () => _ = ShowAsync( input ) );
	}

	internal static Widget GetFocusedInput( Widget window )
	{
		// When the menu bar has focus, Qt still records the window's last focused child.
		try
		{
			var input = QObject.FindOrCreate( (Native.QWidget)GetWindowFocus( window._widget ) ) as Widget;
			return input ?? Application.FocusWidget;
		}
		catch ( Exception exception ) when ( exception is DllNotFoundException or EntryPointNotFoundException )
		{
			return Application.FocusWidget;
		}
	}

	internal static void ShowContextMenu( Widget input, ContextMenuEvent e, Native.QLineEdit lineEdit = default )
	{
		if ( !CanUse( input ) ) return;

		Menu menu = null;
		try
		{
			var nativeMenu = input switch
			{
				LineEdit line => CreateLineEditMenu( line._lineedit ),
				TextEdit text => CreateTextEditMenuAt( text, e.LocalPosition ),
				ComboBox when lineEdit.IsValid => CreateLineEditMenu( lineEdit ),
				_ => IntPtr.Zero
			};
			if ( nativeMenu == IntPtr.Zero ) return;

			menu = new Menu( (Native.QWidget)nativeMenu ) { DeleteOnClose = true };
			menu.AddSeparator();
			AddOption( menu, input );
			var screenPosition = new QtPoint( e.ScreenPosition );
			PopupMenu( nativeMenu, in screenPosition, IntPtr.Zero );
			e.Accepted = true;
		}
		catch ( Exception exception ) when ( exception is DllNotFoundException or EntryPointNotFoundException )
		{
			menu?.Destroy();
		}
	}

	internal static async Task ShowAsync( Widget input )
	{
		// Qt needs to dismiss the menu before we restore the input's focus.
		await Task.Yield();
		await MainThread.Wait();
		if ( !CanUse( input ) || !input.IsActiveWindow ) return;
		input.Focus( activateWindow: false );

		var hasPlasmaKeyboard = await CallPlasmaKeyboardAsync( "get-property", "available" ) == "b true";
		await MainThread.Wait();
		if ( !CanUse( input ) || !input.IsFocused || !input.IsActiveWindow ) return;

		if ( hasPlasmaKeyboard && await CallPlasmaKeyboardAsync( "call", "forceActivate" ) is not null ) return;

		await MainThread.Wait();
		if ( !CanUse( input ) || !input.IsFocused || !input.IsActiveWindow ) return;

		try
		{
			EditorUtility.OpenFolder( "steam://open/keyboard" );
		}
		catch ( Win32Exception ex )
		{
			Log.Warning( ex, "Could not open the on-screen keyboard." );
		}
	}

	static async Task<string> CallPlasmaKeyboardAsync( string command, string member )
	{
		var startInfo = new ProcessStartInfo( "busctl" )
		{
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			ArgumentList =
			{
				"--user", "--timeout=2s", "--auto-start=no", command,
				"org.kde.KWin", "/VirtualKeyboard", "org.kde.kwin.VirtualKeyboard", member
			}
		};

		try
		{
			using var process = Process.Start( startInfo );
			if ( process is null ) return null;

			var output = process.StandardOutput.ReadToEndAsync();
			var error = process.StandardError.ReadToEndAsync();
			await Task.WhenAll( output, error, process.WaitForExitAsync() );
			return process.ExitCode == 0 ? (await output).Trim() : null;
		}
		catch ( Win32Exception )
		{
			return null;
		}
	}

	static IntPtr CreateTextEditMenuAt( TextEdit input, Vector2 viewportPosition )
	{
		var offset = GetTextContentOffset( input._widget );
		var documentPosition = new QtPoint( viewportPosition - new Vector2( (float)offset.X, (float)offset.Y ) );
		return CreateTextEditMenu( input._widget, in documentPosition );
	}

	[StructLayout( LayoutKind.Sequential )]
	readonly struct QtPoint( Vector2 position )
	{
		public readonly int X = (int)position.x;
		public readonly int Y = (int)position.y;
	}

	[StructLayout( LayoutKind.Sequential )]
	readonly struct QtPointF
	{
		public readonly double X;
		public readonly double Y;
	}

	const string QtWidgets = "libQt5Widgets.so.5";

	[DllImport( QtWidgets, EntryPoint = "_ZN9QLineEdit25createStandardContextMenuEv" )]
	static extern IntPtr CreateLineEditMenu( IntPtr input );

	[DllImport( QtWidgets, EntryPoint = "_ZN14QPlainTextEdit25createStandardContextMenuERK6QPoint" )]
	static extern IntPtr CreateTextEditMenu( IntPtr input, in QtPoint position );

	[DllImport( QtWidgets, EntryPoint = "_ZNK14QPlainTextEdit13contentOffsetEv" )]
	static extern QtPointF GetTextContentOffset( IntPtr input );

	[DllImport( QtWidgets, EntryPoint = "_ZN5QMenu5popupERK6QPointP7QAction" )]
	static extern void PopupMenu( IntPtr menu, in QtPoint position, IntPtr action );

	[DllImport( QtWidgets, EntryPoint = "_ZNK7QWidget11focusWidgetEv" )]
	static extern IntPtr GetWindowFocus( IntPtr window );
}
