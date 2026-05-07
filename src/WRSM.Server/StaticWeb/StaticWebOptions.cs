namespace WRSM.Server.StaticWeb;

public sealed class StaticWebOptions
{
    public string WebRoot { get; set; } = Path.Combine(AppContext.BaseDirectory, "web");
}
