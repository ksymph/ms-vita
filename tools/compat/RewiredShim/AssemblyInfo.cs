// The assembly identity must match the reference the game carries:
//   AssemblyRef Rewired_Core, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null
// The name itself comes from the output file name (Rewired_Core.dll); Unity also binds plugin
// MonoScripts by that file name, so the two cannot drift apart.
using System.Reflection;

[assembly: AssemblyTitle("Rewired_Core (Monster Sanctuary Vita shim)")]
[assembly: AssemblyProduct("Rewired compatibility shim")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]
