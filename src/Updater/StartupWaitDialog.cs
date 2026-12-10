using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace XXB.Updater;

internal sealed class StartupWaitDialog : Form
{
    private readonly Label statusLabel = new();
    private readonly Label detailLabel = new();
    private readonly Label countdownLabel = new();
    private readonly ProgressBar progressBar = new();
    private bool closeFromUpdater;

    public StartupWaitDialog(string targetVersion, string previousVersion, TimeSpan timeout)
    {
        Text = "XXB 正在更新";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(450, 168);
        MaximizeBox = false;
        MinimizeBox = true;
        ShowInTaskbar = true;
        TopMost = true;

        statusLabel.AutoSize = false;
        statusLabel.Font = new Font(SystemFonts.MessageBoxFont, FontStyle.Bold);
        statusLabel.Location = new Point(18, 16);
        statusLabel.Size = new Size(414, 24);
        statusLabel.Text = $"正在等待新版 v{targetVersion} 启动确认";

        detailLabel.AutoSize = false;
        detailLabel.Location = new Point(18, 44);
        detailLabel.Size = new Size(414, 38);
        detailLabel.Text = $"启动确认后此窗口会自动关闭；若新版启动失败，会自动恢复到 v{previousVersion}。";

        progressBar.Location = new Point(18, 91);
        progressBar.Size = new Size(414, 16);
        progressBar.Style = ProgressBarStyle.Marquee;
        progressBar.MarqueeAnimationSpeed = 24;

        countdownLabel.AutoSize = false;
        countdownLabel.Location = new Point(18, 119);
        countdownLabel.Size = new Size(414, 24);
        countdownLabel.Text = $"最长等待 {FormatDuration(timeout)}";

        Controls.Add(statusLabel);
        Controls.Add(detailLabel);
        Controls.Add(progressBar);
        Controls.Add(countdownLabel);
        FormClosing += HandleFormClosing;
    }

    public void SetRemaining(TimeSpan remaining)
    {
        if (IsDisposed)
            return;

        countdownLabel.Text = $"等待新版启动确认，剩余 {FormatDuration(remaining)}";
    }

    public void ShowCompleted(string targetVersion)
    {
        if (IsDisposed)
            return;

        statusLabel.Text = $"新版 v{targetVersion} 已完成启动确认";
        detailLabel.Text = "正在清理更新临时文件和旧版本备份。";
        countdownLabel.Text = "更新完成";
        progressBar.Style = ProgressBarStyle.Continuous;
        progressBar.Value = 100;
        Refresh();
    }

    public void ShowRollback(string previousVersion)
    {
        if (IsDisposed)
            return;

        statusLabel.Text = "新版启动确认失败，正在恢复旧版";
        detailLabel.Text = $"正在关闭未确认的新版本，并恢复 v{previousVersion}。";
        countdownLabel.Text = "请稍候，更新器正在回退";
        Refresh();
    }

    public void ShowRollbackFailure()
    {
        if (IsDisposed)
            return;

        statusLabel.Text = "自动恢复尚未完成";
        detailLabel.Text = "请查看错误提示和更新日志；旧版本备份会保留。";
        countdownLabel.Text = "更新器正在整理恢复状态";
        Refresh();
    }

    public void ShowRestored(string previousVersion)
    {
        if (IsDisposed)
            return;

        statusLabel.Text = $"已恢复到旧版 v{previousVersion}";
        detailLabel.Text = "正在重新打开旧版 XXB。";
        countdownLabel.Text = "旧版本已恢复";
        progressBar.Style = ProgressBarStyle.Continuous;
        progressBar.Value = 100;
        Refresh();
    }

    public void PumpMessages()
    {
        if (!IsDisposed)
            Application.DoEvents();
    }

    public void HoldVisible(TimeSpan duration)
    {
        if (IsDisposed)
            return;

        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < duration && !IsDisposed)
        {
            PumpMessages();
            Thread.Sleep(50);
        }
    }

    public void CloseFromUpdater()
    {
        if (IsDisposed)
            return;

        closeFromUpdater = true;
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            statusLabel.Font.Dispose();

        base.Dispose(disposing);
    }

    private void HandleFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (closeFromUpdater || e.CloseReason != CloseReason.UserClosing)
            return;

        e.Cancel = true;
        Hide();
    }

    private static string FormatDuration(TimeSpan duration)
    {
        var totalSeconds = Math.Max(0, (int)Math.Ceiling(duration.TotalSeconds));
        return $"{totalSeconds / 60:00}:{totalSeconds % 60:00}";
    }
}
