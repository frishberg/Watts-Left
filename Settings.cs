using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using Windows.ApplicationModel;
using Windows.Storage;

namespace BatteryChecker;

/// <summary>
/// Remembered window position, the toggles, and the "start with Windows" switch.
///
/// Two homes, same API:
///  - Packaged (Store): ApplicationData settings + the manifest StartupTask.
///  - Unpackaged (.exe download): a JSON file in %LocalAppData%\WattsLeft + the
///    classic HKCU Run key (also shows up in Task Manager > Startup).
/// </summary>
public static class Settings
{
    private const string StartupTaskId = "WattsLeftStartup";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "WattsLeft";

    /// <summary>True when running with package identity (installed from the Store).</summary>
    public static readonly bool IsPackaged = HasPackageIdentity();

    /// <summary>Folder for our files: LocalState when packaged, %LocalAppData%\WattsLeft otherwise.</summary>
    public static readonly string DataFolder = IsPackaged
        ? ApplicationData.Current.LocalFolder.Path
#if PARTY_STRESS
        : Directory.CreateDirectory(Environment.GetEnvironmentVariable("WATTSLEFT_DATA") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WattsLeft")).FullName;   // the test build can keep its own data
#else
        : Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WattsLeft")).FullName;
#endif

    public static (int X, int Y)? WindowPosition
    {
        get => Get("x") is int x && Get("y") is int y ? (x, y) : null;
        set
        {
            if (value is { } p) { Set("x", p.X); Set("y", p.Y); }
        }
    }

    public static bool PartyMode
    {
        get => Get("party") is true;
        set => Set("party", value);
    }

    public static bool ShowStats
    {
        get => Get("stats") is true;
        set => Set("stats", value);
    }

    public static bool ShowGraphs
    {
        get => Get("graphsOn") is true;   // off by default
        set => Set("graphsOn", value);
    }

    /// <summary>The learned rest-of-machine cost (screen, drive, radios) in milliwatts, or null if not learned yet.</summary>
    public static int? LearnedOverheadMilliwatts
    {
        get => Get("overheadMw") as int?;
        set { if (value is { } v) Set("overheadMw", v); else Remove("overheadMw"); }
    }

    /// <summary>How many seconds on battery went into that figure.</summary>
    public static int? LearnedOverheadSeconds
    {
        get => Get("overheadSec") as int?;
        set { if (value is { } v) Set("overheadSec", v); else Remove("overheadSec"); }
    }

    /// <summary>How many times plugged in this laptop's "charging" flag has been contradicted by its stored energy.</summary>
    public static int? FlagWrongCount
    {
        get => Get("flagWrongCount") as int?;
        set { if (value is { } v) Set("flagWrongCount", v); else Remove("flagWrongCount"); }
    }

    /// <summary>Caught wrong twice: plugged in, this laptop's "charging" is never shown until the stored energy confirms it.</summary>
    public static bool FlagUnreliable
    {
        get => Get("flagUnreliable") is true;
        set => Set("flagUnreliable", value);
    }

    public static async Task<bool> StartsWithWindowsAsync()
    {
        if (!IsPackaged)
            return Registry.CurrentUser.OpenSubKey(RunKey)?.GetValue(RunName) is string;
        var task = await StartupTask.GetAsync(StartupTaskId);
        return task.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
    }

    /// <summary>Returns the state after the request. Windows may refuse if the user disabled it in Settings.</summary>
    public static async Task<bool> SetStartsWithWindowsAsync(bool enabled)
    {
        if (!IsPackaged)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled)
                key.SetValue(RunName, $"\"{Environment.ProcessPath}\" --startup");
            else
                key.DeleteValue(RunName, throwOnMissingValue: false);
            return await StartsWithWindowsAsync();
        }
        var task = await StartupTask.GetAsync(StartupTaskId);
        if (enabled)
            await task.RequestEnableAsync();
        else
            task.Disable();
        return await StartsWithWindowsAsync();
    }

    // ---- storage -------------------------------------------------------------

    // The window writes from the UI thread and the draw model from the reader's background thread, so every
    // touch of the store goes through one lock. A damaged or hand-edited value reads as "not set", never a crash.
    private static readonly object Gate = new();

    private static object? Get(string key)
    {
        lock (Gate)
        {
            try
            {
                if (IsPackaged)
                    return ApplicationData.Current.LocalSettings.Values[key];
                return Json.TryGetValue(key, out var v) ? v.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Number => v.TryGetInt32(out var n) ? n : null,
                    _ => null,
                } : null;
            }
            catch { return null; }
        }
    }

    private static void Set(string key, object value)
    {
        lock (Gate)
        {
            try
            {
                if (IsPackaged) { ApplicationData.Current.LocalSettings.Values[key] = value; return; }
                Json[key] = JsonSerializer.SerializeToElement(value, value is bool ? SettingsJson.Default.Boolean : SettingsJson.Default.Int32);
                Save();
            }
            catch { }
        }
    }

    private static void Remove(string key)
    {
        lock (Gate)
        {
            try
            {
                if (IsPackaged) { ApplicationData.Current.LocalSettings.Values.Remove(key); return; }
                if (Json.Remove(key)) Save();
            }
            catch { }
        }
    }

    /// <summary>Write to a side file and swap it in, so a crash or power cut mid-write never leaves half a file.</summary>
    private static void Save()
    {
        string tmp = JsonFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(Json, SettingsJson.Default.DictionaryStringJsonElement));
        File.Move(tmp, JsonFile, overwrite: true);
    }

    private static readonly string JsonFile = Path.Combine(DataFolder, "settings.json");
    private static readonly Dictionary<string, JsonElement> Json = LoadJson();

    private static Dictionary<string, JsonElement> LoadJson()
    {
        if (IsPackaged) return new();
        try
        {
            if (File.Exists(JsonFile))
                return JsonSerializer.Deserialize(File.ReadAllText(JsonFile), SettingsJson.Default.DictionaryStringJsonElement) ?? new();
        }
        catch { }
        return new();
    }

    private static bool HasPackageIdentity()
    {
        int length = 0;
        int rc = GetCurrentPackageFullName(ref length, null);
        return rc != 15700;   // APPMODEL_ERROR_NO_PACKAGE
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, char[]? packageFullName);
}

[System.Text.Json.Serialization.JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[System.Text.Json.Serialization.JsonSerializable(typeof(bool))]
[System.Text.Json.Serialization.JsonSerializable(typeof(int))]
internal partial class SettingsJson : System.Text.Json.Serialization.JsonSerializerContext { }
