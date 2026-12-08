namespace SHKRIntegration.Options;



public sealed class ShkrVendorOptions
{
    public const string SectionName = "Vendor";

    public bool DailyRunEnabled { get; set; } = true;

    public TimeSpan DailyRunTimeUtc { get; set; } = TimeSpan.FromHours(2);

    public int InitialLookbackDays { get; set; } = 7;
}
