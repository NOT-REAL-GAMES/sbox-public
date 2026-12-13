using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Tasks;

namespace Editor;

internal static class ConsoleKeyboard
{
	internal static async Task ShowAsync( LineEdit input )
	{
		var hasPlasmaKeyboard = await CallPlasmaKeyboardAsync( "get-property", "available" ) == "b true";
		await MainThread.Wait();

		// Restore the text target after the context menu has released focus.
		if ( !input.IsValid || !input.IsActiveWindow ) return;
		input.Focus( activateWindow: false );

		if ( hasPlasmaKeyboard && await CallPlasmaKeyboardAsync( "call", "forceActivate" ) is not null ) return;

		await MainThread.Wait();
		if ( !input.IsValid || !input.IsActiveWindow ) return;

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
}
