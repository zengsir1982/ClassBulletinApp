using System;

namespace ClassBulletinApp;

public partial class MainWindow
{
    /// <summary>打开主花名册维护页（C1）。窗口内每次修改已自动保存并备份，关闭后刷新工作台状态即可。</summary>
    private void OpenRosterBook()
    {
        try
        {
            var dlg = new RosterBookWindow(this);
            dlg.ShowDialog();
            RefreshTodayPage();
            var stats = ScheduleCore.Roster.ClassRosterService.Stats(ScheduleCore.Roster.ClassRosterStore.Load());
            TxtStatus.Text = $"学生花名册已关闭（在册 {stats.Active} 人 / 共 {stats.Total} 人；修改已自动保存，可在花名册页撤销）。";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "打开学生花名册失败：" + ex.Message;
        }
    }
}
