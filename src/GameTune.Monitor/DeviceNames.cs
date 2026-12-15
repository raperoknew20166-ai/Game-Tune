namespace GameTune.Monitor;

public static class DeviceNames
{
    /// <summary>«NVIDIA GeForce RTX 5070» → «RTX 5070», «AMD Ryzen 7 9800X3D 8-Core Processor» → «Ryzen 7 9800X3D».</summary>
    public static string? Short(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        var text = name.Replace("NVIDIA ", "").Replace("GeForce ", "").Replace("AMD ", "").Replace("Intel(R) ", "").Replace("Core(TM) ", "")
            .Replace("(R)", "").Replace("(TM)", "");
        var cut = text.IndexOf(" with ", StringComparison.OrdinalIgnoreCase);
        if (cut > 0) text = text[..cut];
        cut = text.IndexOf("-Core", StringComparison.OrdinalIgnoreCase);
        if (cut > 0) text = text[..text.LastIndexOf(' ', cut)];
        cut = text.IndexOf(" CPU", StringComparison.OrdinalIgnoreCase);
        if (cut > 0) text = text[..cut];
        return text.Trim();
    }

}
