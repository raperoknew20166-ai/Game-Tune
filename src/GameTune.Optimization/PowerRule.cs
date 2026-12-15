using GameTune.Diagnostics;
using GameTune.Windows.Power;

namespace GameTune.Optimization;

public enum PlanDecision
{
    Ready, AlreadyBalanced, UnsupportedWindows, DiagnosticsIncomplete, HealthReview,
    UnknownPlan, CustomPlan, MainsRequired, BalancedUnavailable, RecoveryRequired,
}

public static class PowerRule
{
    public const string Id = "win.power.saver-to-balanced.v1";
    public const string Documentation =
        "https://learn.microsoft.com/en-us/windows/win32/power/managing-power-schemes";

    public static PlanDecision Evaluate(DiagnosticReport report, PowerSnapshot power,
        bool platformSupported, bool journalReady)
    {
        if (!journalReady)
            return PlanDecision.RecoveryRequired;
        if (!platformSupported)
            return PlanDecision.UnsupportedWindows;
        if (power.ActiveScheme == PowerSchemes.Balanced)
            return PlanDecision.AlreadyBalanced;
        if (power.ActiveScheme is null)
            return PlanDecision.UnknownPlan;
        if (power.ActiveScheme != PowerSchemes.PowerSaver)
            return PlanDecision.CustomPlan;
        if (power.OnAcPower is not true)
            return PlanDecision.MainsRequired;
        if (!power.BalancedAvailable)
            return PlanDecision.BalancedUnavailable;
        return ReviewHealth(report);
    }

    public static PlanDecision ReviewHealth(DiagnosticReport report)
    {
        if (report.Findings.Any(finding => finding.Level == FindingLevel.Error ||
            finding.Key is "unexpected_shutdowns" or "hardware_error_events" or "disk_io_events" or
                "display_reset_events" or "gpu_device_problem"))
        {
            return PlanDecision.HealthReview;
        }

        if (report.ComponentsChecked < 7 ||
            report.Findings.Any(finding => finding.Key is "events_unavailable" or "events_partial"))
        {
            return PlanDecision.DiagnosticsIncomplete;
        }

        return PlanDecision.Ready;
    }
}
