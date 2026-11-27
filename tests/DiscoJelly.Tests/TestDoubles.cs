using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;

namespace DiscoJelly.Tests;

/// <summary>
/// Minimal IApplicationPaths returning a throwaway directory. BasePlugin's
/// ctor only reads PluginsPath; configuration is loaded lazily so no files
/// are touched unless a test explicitly asks for Configuration.
/// </summary>
internal sealed class FakeApplicationPaths : IApplicationPaths
{
    public string ProgramDataPath { get; } = Path.Combine(Path.GetTempPath(), "discojelly-tests");

    public string WebPath { get; } = string.Empty;

    public string ProgramSystemPath { get; } = string.Empty;

    public string DataPath { get; } = Path.Combine(Path.GetTempPath(), "discojelly-tests");

    public string ImageCachePath { get; } = string.Empty;

    public string PluginsPath { get; } = Path.Combine(Path.GetTempPath(), "discojelly-tests", "plugins");

    public string PluginConfigurationsPath { get; } = Path.Combine(Path.GetTempPath(), "discojelly-tests", "config");

    public string LogDirectoryPath { get; } = string.Empty;

    public string ConfigurationDirectoryPath { get; } = string.Empty;

    public string SystemConfigurationFilePath { get; } = string.Empty;

    public string CachePath { get; } = string.Empty;

    public string TempDirectory { get; } = string.Empty;

    public string VirtualDataPath { get; } = string.Empty;

    public string TrickplayPath { get; } = string.Empty;

    public string BackupPath { get; } = string.Empty;

    public void MakeSanityCheckOrThrow()
    {
        // Test double: no filesystem side effects.
    }

    public void CreateAndCheckMarker(string path, string markerName, bool recursive = false)
    {
        // Test double: no filesystem side effects.
    }
}

/// <summary>
/// No-op IXmlSerializer. Returns a fresh default instance on deserialize so
/// Plugin.Configuration works even when no config file exists.
/// </summary>
internal sealed class FakeXmlSerializer : IXmlSerializer
{
    public object DeserializeFromStream(Type type, Stream stream) => Activator.CreateInstance(type)!;

    public void SerializeToStream(object obj, Stream stream)
    {
        // Test double: nothing to write.
    }

    public void SerializeToFile(object obj, string file)
    {
        // Test double: nothing to write.
    }

    public object DeserializeFromFile(Type type, string file) => Activator.CreateInstance(type)!;

    public object DeserializeFromBytes(Type type, byte[] buffer) => Activator.CreateInstance(type)!;
}
