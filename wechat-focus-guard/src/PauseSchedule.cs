using System;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text;

internal enum PausePhase
{
    Inactive,
    Available,
    Paused,
    Cooldown
}

internal sealed class PauseSchedule
{
    internal const decimal MinimumMinutes = 0.1m;
    internal const decimal MaximumMinutes = 525600m;
    private static readonly DateTime UnsetTime = new DateTime(0, DateTimeKind.Utc);
    internal static readonly PauseSchedule Default = new PauseSchedule(
        5m, 90m, false, UnsetTime, UnsetTime);

    internal readonly decimal PauseMinutes;
    internal readonly decimal CooldownMinutes;
    internal readonly bool Activated;
    internal readonly DateTime ResumeAt;
    internal readonly DateTime CooldownUntil;

    internal PauseSchedule(decimal pauseMinutes, decimal cooldownMinutes, bool activated,
        DateTime resumeAt, DateTime cooldownUntil)
    {
        if (pauseMinutes < MinimumMinutes || pauseMinutes > MaximumMinutes ||
            cooldownMinutes < MinimumMinutes || cooldownMinutes > MaximumMinutes)
            throw new ArgumentOutOfRangeException("pauseMinutes");
        if (resumeAt > cooldownUntil || (resumeAt == UnsetTime && cooldownUntil != UnsetTime) ||
            (!activated && resumeAt != UnsetTime))
            throw new ArgumentException("Invalid pause schedule.");

        PauseMinutes = pauseMinutes;
        CooldownMinutes = cooldownMinutes;
        Activated = activated;
        ResumeAt = resumeAt;
        CooldownUntil = cooldownUntil;
    }

    internal PausePhase GetPhase(DateTime now)
    {
        if (!Activated) return PausePhase.Inactive;
        if (now < ResumeAt) return PausePhase.Paused;
        return now < CooldownUntil ? PausePhase.Cooldown : PausePhase.Available;
    }

    internal PauseSchedule Activate()
    {
        return Activated ? this : new PauseSchedule(PauseMinutes, CooldownMinutes, true, ResumeAt, CooldownUntil);
    }

    internal PauseSchedule Pause(DateTime now)
    {
        if (GetPhase(now) != PausePhase.Available) return this;
        DateTime resumeAt = now.AddMinutes((double)PauseMinutes);
        return new PauseSchedule(PauseMinutes, CooldownMinutes, true, resumeAt,
            resumeAt.AddMinutes((double)CooldownMinutes));
    }

    internal PauseSchedule Resume(DateTime now)
    {
        if (GetPhase(now) != PausePhase.Paused) return Activate();
        return new PauseSchedule(PauseMinutes, CooldownMinutes, true, now, now + (CooldownUntil - ResumeAt));
    }

    internal PauseSchedule WithDurations(decimal pauseMinutes, decimal cooldownMinutes)
    {
        return new PauseSchedule(pauseMinutes, cooldownMinutes, Activated, ResumeAt, CooldownUntil);
    }
}

internal sealed class PauseScheduleStore
{
    private const string Header = "WechatArticleGuard pause schedule v1";
    private static readonly CultureInfo Format = CultureInfo.InvariantCulture;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private readonly string path;

    internal PauseScheduleStore(string path)
    {
        this.path = path;
    }

    internal PauseSchedule Load()
    {
        try {
            if (path == null) return PauseSchedule.Default;
            string[] lines = File.ReadAllLines(path, Utf8);
            if (lines.Length != 6 || lines[0] != Header) return PauseSchedule.Default;
            return new PauseSchedule(decimal.Parse(lines[1], Format), decimal.Parse(lines[2], Format),
                bool.Parse(lines[3]), ReadTime(lines[4]), ReadTime(lines[5]));
        } catch (IOException) {
        } catch (UnauthorizedAccessException) {
        } catch (SecurityException) {
        } catch (FormatException) {
        } catch (OverflowException) {
        } catch (ArgumentException) {
        }
        return PauseSchedule.Default;
    }

    internal void Save(PauseSchedule state)
    {
        if (path == null) throw new IOException("无法找到当前用户的本地配置目录。");
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, Utf8)) {
                writer.WriteLine(Header);
                writer.WriteLine(state.PauseMinutes.ToString(Format));
                writer.WriteLine(state.CooldownMinutes.ToString(Format));
                writer.WriteLine(state.Activated);
                writer.WriteLine(state.ResumeAt.Ticks.ToString(Format));
                writer.WriteLine(state.CooldownUntil.Ticks.ToString(Format));
                writer.Flush();
                stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        } finally {
            try {
                File.Delete(temporary);
            } catch (IOException) {
            } catch (UnauthorizedAccessException) {
            } catch (SecurityException) {
            }
        }
    }

    private static DateTime ReadTime(string ticks)
    {
        return new DateTime(long.Parse(ticks, Format), DateTimeKind.Utc);
    }
}
