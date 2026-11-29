' HECATE dock audio switch - manual switch, no console window
'
' Writes override.txt next to this file; the running daemon applies it within about a
' second and keeps it until the next dock event clears it. Done through wscript.exe so
' nothing flashes on screen, which matters for a keyboard shortcut.
'
' usage: wscript.exe switch.vbs inuse      force the headset
'        wscript.exe switch.vbs docked     force the speakers
'        (headset / external are accepted as aliases)

Option Explicit

Dim fso, here, state, path, f

If WScript.Arguments.Count = 0 Then WScript.Quit 1

state = LCase(Trim(WScript.Arguments(0)))
If state = "headset" Then state = "inuse"
If state = "external" Then state = "docked"
If state <> "inuse" And state <> "docked" Then WScript.Quit 1

Set fso = CreateObject("Scripting.FileSystemObject")
here = fso.GetParentFolderName(WScript.ScriptFullName)
path = fso.BuildPath(here, "override.txt")

Set f = fso.CreateTextFile(path, True, False)
f.Write state
f.Close
