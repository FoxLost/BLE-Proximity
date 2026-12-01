using BLEProximity.Models;

namespace BLEProximity.Services;

public class ConfigChangedEventArgs : EventArgs
{
    public AppConfig Config { get; set; } = null!;
}

public interface IConfigManager
{
    AppConfig Load();
    bool Save(AppConfig config);
    event EventHandler<ConfigChangedEventArgs>? ConfigChanged;
}
