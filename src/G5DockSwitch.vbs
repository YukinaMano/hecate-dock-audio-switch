' HECATE dock audio switch - hidden launcher
'
' Starts the PowerShell daemon with no console window. wscript.exe is a signed
' Microsoft binary, so Smart App Control allows it, and window style 0 keeps the
' console from flashing at logon (which a direct powershell.exe task action does).

Option Explicit

Dim shell, fso, here, script, ps, cmd
Set shell = CreateObject("WScript.Shell")
Set fso   = CreateObject("Scripting.FileSystemObject")

here   = fso.GetParentFolderName(WScript.ScriptFullName)
script = fso.BuildPath(here, "G5DockSwitch.ps1")

If Not fso.FileExists(script) Then
    WScript.Quit 2
End If

ps = shell.ExpandEnvironmentStrings("%SystemRoot%") & "\System32\WindowsPowerShell\v1.0\powershell.exe"

cmd = """" & ps & """" _
    & " -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden" _
    & " -File """ & script & """ --daemon"

' 0 = hidden window, False = do not wait
shell.Run cmd, 0, False
