using System.IO;
using System.Text;
using System.Text.Json;
using BLEProximity.Helpers;
using BLEProximity.Models;
namespace BLEProximity.Services;

public class ConfigManager : IConfigManager
{
    private static readonly string DefaultConfigDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "BLE Proximity");

    private static readonly string DefaultConfigFilePath = Path.Combine(DefaultConfigDirectory, "config.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly string _configDirectory;
    private readonly string _configFilePath;
    private readonly INotificationService _notificationService;

    private AppConfig _currentConfig = new();

    public event EventHandler<ConfigChangedEventArgs>? ConfigChanged;

    /// <summary>
    /// Creates a ConfigManager with default paths and MessageBox notifications.
    /// </summary>
    public ConfigManager()
        : this(DefaultConfigDirectory, DefaultConfigFilePath, new MessageBoxNotificationService())
    {
    }

    /// <summary>
    /// Creates a ConfigManager with configurable paths and notification service for testability.
    /// </summary>
    public ConfigManager(string configDirectory, string configFilePath, INotificationService notificationService)
    {
        _configDirectory = configDirectory;
        _configFilePath = configFilePath;
        _notificationService = notificationService;
    }

    public AppConfig Load()
    {
        try
        {
            var json = File.ReadAllText(_configFilePath);
            var config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
            if (config is null)
            {
                return HandleMalformedConfig();
            }

            _currentConfig = AppConfigValidation.Normalize(config);
            return _currentConfig;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            _currentConfig = new AppConfig();
            if (!TryWriteAtomically(_currentConfig, out var error))
                ShowPersistenceError("load", error!);
            return _currentConfig;
        }
        catch (JsonException)
        {
            return HandleMalformedConfig();
        }
        catch (IOException ex)
        {
            ShowPersistenceError("load", ex);
            return _currentConfig;
        }
        catch (UnauthorizedAccessException ex)
        {
            ShowPersistenceError("load", ex);
            return _currentConfig;
        }
    }

    public bool Save(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var normalized = AppConfigValidation.Normalize(config);
        if (!TryWriteAtomically(normalized, out var error))
        {
            ShowPersistenceError("save", error!);
            return false;
        }

        _currentConfig = normalized;
        ConfigChanged?.Invoke(this, new ConfigChangedEventArgs { Config = normalized });
        return true;
    }

    /// <summary>
    /// Gets the current in-memory configuration.
    /// </summary>
    public AppConfig CurrentConfig => _currentConfig;

    private AppConfig HandleMalformedConfig()
    {
        var backupSucceeded = false;
        try
        {
            var backupPath = _configFilePath + ".bak";
            File.Move(_configFilePath, backupPath, overwrite: true);
            backupSucceeded = true;
        }
        catch (IOException)
        {
            // Keep the malformed source intact if it cannot be moved.
        }
        catch (UnauthorizedAccessException)
        {
            // Keep the malformed source intact if it cannot be moved.
        }

        _currentConfig = AppConfigValidation.Normalize(CreateDefaultConfig());
        if (backupSucceeded && !TryWriteAtomically(_currentConfig, out var writeError))
        {
            ShowPersistenceError("recover", writeError!);
        }

        _notificationService.ShowWarning(
            backupSucceeded
                ? "The configuration file was corrupted and has been reset to default values.\n\nThe corrupt file has been renamed with a .bak extension."
                : "The configuration file is corrupted. Default values are being used, but the corrupt file could not be backed up or replaced.",
            "Configuration Reset");

        return _currentConfig;
    }

    private static AppConfig CreateDefaultConfig() => new();

    private bool TryWriteAtomically(AppConfig config, out Exception? error)
    {
        error = null;
        string? temporaryPath = null;
        try
        {
            var directory = Path.GetDirectoryName(_configFilePath);
            if (string.IsNullOrEmpty(directory))
                directory = _configDirectory;
            Directory.CreateDirectory(directory);
            temporaryPath = Path.Combine(directory, $".{Path.GetFileName(_configFilePath)}.{Guid.NewGuid():N}.tmp");
            var json = JsonSerializer.Serialize(config, JsonOptions);
            using (var stream = new FileStream(
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       4096,
                       FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(json);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, _configFilePath, overwrite: true);
            temporaryPath = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex;
            return false;
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort cleanup after a failed commit.
                }
            }
        }
    }

    private void ShowPersistenceError(string operation, Exception error)
    {
        _notificationService.ShowError(
            $"Failed to {operation} configuration: {error.Message}",
            "Configuration Error");
    }
}
