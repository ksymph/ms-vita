// Stub for Rewired's Windows backend.
//
// The game's Assembly-CSharp references exactly one member from Rewired_Windows:
//
//     return Main.GetPlatformInitializer();
//
// in Rewired_Core's platform wrapper. The real assembly is a Windows-only native-backed
// backend that cannot load or AOT-compile for the Vita. Returning null makes Rewired fall
// back to the Unity input backend, which is what the POC uses.
//
// Keep the type name, namespace and member signature identical: the reference is a direct
// call, so a mismatch breaks assembly load and (as everywhere in Unity 2018) silently
// disables every script in the referencing assembly.

namespace Rewired.Utils.Platforms.Windows
{
    public static class Main
    {
        public static object GetPlatformInitializer()
        {
            return null;
        }
    }
}
