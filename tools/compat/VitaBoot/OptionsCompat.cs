using System;
using System.IO;
using System.Runtime.Serialization.Formatters.Binary;

namespace MS.Vita
{
    /// <summary>
    /// BinaryFormatter replacement for SaveGameManager's options serializers.
    ///
    /// The game builds <c>XmlSerializer</c> instances for <c>OptionsSaveGameData</c> and
    /// <c>VideoOptionsSaveGameData</c>. XmlSerializer's constructor uses Reflection.Emit, which
    /// IL2CPP does not implement, so both options files could never be written or read (the
    /// methods were stubbed out). Both data classes are plain [Serializable] field bags, and
    /// BinaryFormatter is already proven on this port by the save-game round-trip (run 26).
    /// </summary>
    public static class OptionsCompat
    {
        public static bool Save(string path, object data)
        {
            try
            {
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }
                using (FileStream stream = File.Create(path))
                {
                    new BinaryFormatter().Serialize(stream, data);
                }
                return true;
            }
            catch (Exception e)
            {
                BootLog.Log("options save failed (" + path + "): " + e.GetType().Name + ": " + e.Message);
                return false;
            }
        }

        public static object Load(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using (FileStream stream = File.OpenRead(path))
                {
                    return new BinaryFormatter().Deserialize(stream);
                }
            }
            catch (Exception e)
            {
                BootLog.Log("options load failed (" + path + "): " + e.GetType().Name + ": " + e.Message);
                return null;
            }
        }
    }
}
