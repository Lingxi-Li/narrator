namespace Narrator.Core.Config;

public sealed class ConfigLoadResult
{
    public bool IsSuccess => Config is not null && Errors.Count == 0;
    public AppConfig? Config { get; }
    public IReadOnlyList<string> Errors { get; }

    private ConfigLoadResult(AppConfig? config, IReadOnlyList<string> errors)
    {
        Config = config;
        Errors = errors;
    }

    public static ConfigLoadResult Success(AppConfig config) => new(config, Array.Empty<string>());

    public static ConfigLoadResult Failure(IReadOnlyList<string> errors) => new(null, errors);

    public static ConfigLoadResult Failure(string error) => new(null, [error]);
}
