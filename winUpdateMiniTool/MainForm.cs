using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Threading.Tasks;
using System.Windows.Forms;
using sergiye.Common;
using winUpdateMiniTool.Common;
using winUpdateMiniTool.Properties;
using WUApiLib;

namespace winUpdateMiniTool;

internal partial class MainForm : Form {

  private static Timer mTimer;
  private readonly WuAgent agent;
  private readonly int idleDelay;
  private readonly Gpo.Respect mGpoRespect;
  private readonly float mWinVersion;
  private bool allowShowDisplay = true;
  private bool autoSearchRunning;
  private bool maintenanceRunning;
  private AutoUpdateOptions autoUpdate = AutoUpdateOptions.No;
  private bool bUpdateList;
  private bool checkChecks;
  private UpdateLists currentList = UpdateLists.UpdateHistory;
  private bool doUpdate;
  private bool exiting;
  private bool ignoreChecks;
  private DateTime lastOverdueBalloon = DateTime.MinValue;
  private DateTime lastNewUpdatesBalloon = DateTime.MinValue;
  private DateTime lastCheck = DateTime.MaxValue;
  private DateTime nextAutoCheckAttempt = DateTime.MinValue;
  private string mSearchFilter;
  private bool mSuspendUpdate;
  private bool resultShown;
  private bool suspendChange;
  private ToolStripMenuItem wuauMenu;

  public MainForm() {
    InitializeComponent();

    Icon = Icon.ExtractAssociatedIcon(Updater.CurrentFileLocation);
    notifyIcon.Icon = Icon;
    notifyIcon.Text = Updater.ApplicationTitle;

    TryApplyUIFont();
    ApplyDefaultColumnWidths();
    updateView.FontChanged += updateView_FontChanged;
    RestorePosition();

    if (Program.TestArg("-tray")) {
      allowShowDisplay = false;
      notifyIcon.Visible = true;
    }

    if (!OSHelper.IsRunningAsUwp())
      Text = Updater.ApplicationTitle;

    AppLog.Logger += LineLogger;
    ReplaceContextMenu(logBox, BuildLogContextMenu());

    foreach (var line in AppLog.GetLog())
      logBox.AppendText(line + Environment.NewLine);
    logBox.ScrollToCaret();

    agent = WuAgent.GetInstance();
    agent.Progress += OnProgress;
    agent.UpdatesChanged += OnUpdates;
    agent.Finished += OnFinished;

    ApplyLocalization();

    if (!agent.IsActive()) {
      // Started in the tray, typically at logon: do not pop up a dialog before the user opens the window.
      if (Program.TestArg("-tray"))
        AppLog.Line(Strings.Log_WuServiceUnavailableHint);
      else if (MessageBox.Show(Strings.Msg_WuServiceUnavailable, Updater.ApplicationTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes) {
        agent.EnableWuAuServ();
        agent.Init();
      }
    }

    mSuspendUpdate = true;
    chkDrivers.CheckState = (CheckState)Gpo.GetDriverAu();

    mGpoRespect = Gpo.GetRespect();
    mWinVersion = Gpo.GetWinVersion();

    if (mWinVersion < 10) // 8.1 or below
      chkHideWU.Enabled = false;
    chkHideWU.Checked = Gpo.IsUpdatePageHidden();

    if (mGpoRespect == Gpo.Respect.Partial || mGpoRespect == Gpo.Respect.None)
      radSchedule.Enabled = radDownload.Enabled = radNotify.Enabled = false;
    else if (mGpoRespect == Gpo.Respect.Unknown)
      AppLog.Line(Strings.Log_UnknownEdition);

    if (mGpoRespect == Gpo.Respect.None)
      chkBlockMS.Enabled = false;
    chkBlockMS.CheckState = (CheckState)Gpo.GetBlockMs();

    switch (Gpo.GetAu(out var day, out var time)) {
      case Gpo.AuOptions.Default:
        radDefault.Checked = true;
        break;
      case Gpo.AuOptions.Disabled:
        radDisable.Checked = true;
        break;
      case Gpo.AuOptions.Notification:
        radNotify.Checked = true;
        break;
      case Gpo.AuOptions.Download:
        radDownload.Checked = true;
        break;
      case Gpo.AuOptions.Scheduled:
        radSchedule.Checked = true;
        break;
    }

    try {
      dlShDay.SelectedIndex = day;
      dlShTime.SelectedIndex = time;
    }
    catch {
      // ignored
    }

    if (mWinVersion >= 10) // 10 or abive
      chkDisableAU.Checked = Gpo.GetDisableAu();

    if (mWinVersion < 6.2) // win 7 or below
      chkStore.Enabled = false;
    chkStore.Checked = Gpo.GetStoreAu();

    try {
      dlAutoCheck.SelectedIndex = MiscFunc.ParseInt(GetConfig("AutoUpdate", "0"));
    }
    catch {
      // ignored
    }

    if (Program.IsAutoStart())
      chkAutoRun_CheckedChanged(null, EventArgs.Empty);
    if (OSHelper.IsRunningAsUwp() && chkAutoRun.CheckState == CheckState.Checked)
      chkAutoRun.Enabled = false;
    idleDelay = MiscFunc.ParseInt(GetConfig("IdleDelay", "20"));
    chkNoUAC.Checked = Program.IsSkipUacRun();
    chkNoUAC.Enabled = OSHelper.IsAdministrator();
    chkNoUAC.Visible = chkNoUAC.Enabled || chkNoUAC.Checked || !OSHelper.IsRunningAsUwp();

    chkOffline.Checked = MiscFunc.ParseInt(GetConfig("Offline", "0")) != 0;
    chkDownload.Checked = MiscFunc.ParseInt(GetConfig("Download", "1")) != 0;
    chkManual.Checked = MiscFunc.ParseInt(GetConfig("Manual", "0")) != 0;
    chkAutoRestart.Checked = MiscFunc.ParseInt(GetConfig("AutoRestartAfterInstall", "0")) != 0;
    cbRestartDelay.SelectedIndex = GetRestartDelayIndex(MiscFunc.ParseInt(GetConfig("AutoRestartDelay", "0")));
    UpdateAutoRestartControls();
    if (!OSHelper.IsAdministrator()) {
      if (OSHelper.IsRunningAsUwp()) {
        chkOffline.Enabled = false;
        chkOffline.Checked = false;

        chkManual.Enabled = false;
        chkManual.Checked = true;
      }

      chkMsUpd.Enabled = false;
    }

    chkMsUpd.Checked = agent.IsActive() && agent.TestService(WuAgent.MsUpdGuid);

    // Note: when running in the UWP sandbox we cant write the real registry even as admins
    if (!OSHelper.IsAdministrator() || OSHelper.IsRunningAsUwp())
      foreach (Control ctl in gbxAutoUpdate.Controls)
        ctl.Enabled = false;

    chkOld.Checked = MiscFunc.ParseInt(GetConfig("IncludeOld", "0")) != 0;
    var source = GetConfig("Source", "Windows Update");

    var online = Program.GetArg("-online");
    if (online != null) {
      chkOffline.Checked = false;
      if (online.Length > 0)
        source = agent.GetServiceName(online, true);
    }

    var offline = Program.GetArg("-offline");
    if (offline != null) {
      chkOffline.Checked = true;
      if (offline.Equals("download", StringComparison.CurrentCultureIgnoreCase))
        chkDownload.Checked = true;
      else if (offline.Equals("no_download", StringComparison.CurrentCultureIgnoreCase))
        chkDownload.Checked = false;
    }

    if (Program.TestArg("-manual"))
      chkManual.Checked = true;

    try {
      lastCheck = DateTime.Parse(GetConfig("LastCheck"), CultureInfo.InvariantCulture);
      AppLog.Line(Strings.Log_LastChecked,
          lastCheck.ToString(CultureInfo.CurrentCulture.DateTimeFormat.ShortDatePattern));
    }
    catch {
      lastCheck = DateTime.Now;
    }

    LoadProviders(source);

    chkGrupe.Checked = MiscFunc.ParseInt(GetConfig("GroupUpdates", "1")) != 0;
    updateView.ShowGroups = chkGrupe.Checked;

    mSuspendUpdate = false;

    if (Program.TestArg("-provisioned"))
      gbxAutoUpdate.Enabled = false;

    BuildTrayMenu();

    BuildToolsMenu();

    UpdateCounts();
    SwitchList(UpdateLists.UpdateHistory);

    doUpdate = Program.TestArg("-update");

    mTimer = new Timer();
    mTimer.Interval = 250; // 4 times per second
    mTimer.Tick += OnTimedEvent;
    mTimer.Enabled = true;

    Updater.Subscribe(
      (message, isError) => ShowOnUiThread(() => MessageBox.Show(Visible ? this : null, message, Updater.ApplicationTitle, MessageBoxButtons.OK, isError ? MessageBoxIcon.Warning : MessageBoxIcon.Information)),
      (message) => ShowOnUiThread(() => MessageBox.Show(Visible ? this : null, message, Updater.ApplicationTitle, MessageBoxButtons.OKCancel, MessageBoxIcon.Question)) == DialogResult.OK,
      ExitApplication,
      MiscFunc.ParseInt(GetConfig("AppAutoUpdate", "0")) != 0
    );
    chkAutoUpdateApp.Checked = Updater.AutoUpdate;
    chkLoadLists.Checked = agent.RestoreLists;
    InitializeTheme();
  }

  #region themes

  private void OnThemeCurrentChanged() {

    btnSearch.Image = Theme.Current.GetBitmapFromImage(Resources.icons8_available_updates_32, new Size(25, 25));
    btnInstall.Image = Theme.Current.GetBitmapFromImage(Resources.icons8_software_installer_32, new Size(25, 25));
    btnDownload.Image = Theme.Current.GetBitmapFromImage(Resources.icons8_downloading_updates_32, new Size(25, 25));
    btnUnInstall.Image = Theme.Current.GetBitmapFromImage(Resources.icons8_trash_32, new Size(25, 25));
    btnHide.Image = Theme.Current.GetBitmapFromImage(Resources.icons8_hide_32, new Size(25, 25));
    btnGetLink.Image = Theme.Current.GetBitmapFromImage(Resources.icons8_link_32, new Size(25, 25));
    btnCancel.Image = Theme.Current.GetBitmapFromImage(Resources.icons8_cancel_32, new Size(25, 25));

  }

  private void InitializeTheme() {

    ThemeSupport.Initialize(Program.IniReadValue("Root", "Theme"), id => Program.IniWriteValue("Root", "Theme", id), "winUpdateMiniTool.themes");
    ThemeSupport.Changed += OnThemeCurrentChanged;
    ThemedWindowTitle.Attach(this, mainMenu, WindowTitleStyle.ThemeColors);

    themeMenuItem.DropDownItems.Clear();
    var currentItem = CustomTheme.FillThemesMenu((title, theme, onClick) => {
      if (theme == null && onClick == null) {
        themeMenuItem.DropDownItems.Add(title);
        return null;
      }
      var item = new ToolStripRadioButtonMenuItem(title, null, onClick);
      themeMenuItem.DropDownItems.Add(item);
      return item;
    },
    null, ThemeSupport.CurrentId, "winUpdateMiniTool.themes");
    if (currentItem != null)
      currentItem.Checked = true;
    OnThemeCurrentChanged();
    ThemeSupport.Apply(this);
  }

  #endregion

  protected override void WndProc(ref Message m) {
    if (m.Msg == WinApiHelper.WM_SHOWME) {
      notifyIcon_BalloonTipClicked(null, null);
      Visible = true;
      WindowState = FormWindowState.Normal;
      Activate();
      BringToFront();
      WinApiHelper.SetForegroundWindow(Handle);
    }
    else {
      base.WndProc(ref m);
    }
  }

  private void siteToolStripMenuItem_Click(object sender, EventArgs e) {
    Updater.VisitAppSite();
  }

  #region localization

  /// <summary>
  ///     Applies every user interface text from the resources of the current language. Called again after
  ///     the user switches the language, so the whole window is translated without restarting.
  /// </summary>
  private void ApplyLocalization() {

    fileToolStripMenuItem.Text = Strings.Menu_File;
    cleanToolStripMenuItem.Text = Strings.Menu_CleanCache;
    optimizeToolStripMenuItem.Text = Strings.Menu_OptimizeKernel;
    restoreDefaultsToolStripMenuItem.Text = Strings.Menu_RestoreDefaults;
    exitToolStripMenuItem.Text = Strings.Menu_Exit;

    optionsToolStripMenuItem.Text = Strings.Menu_Options;
    toolsToolStripMenuItem.Text = Strings.Menu_Tools;
    chkAutoRun.Text = Strings.Menu_AutoRun;
    chkAutoUpdateApp.Text = Strings.Menu_AutoUpdateApp;
    chkNoUAC.Text = Strings.Menu_AlwaysAdmin;
    chkLoadLists.Text = Strings.Menu_RestoreLists;
    themeMenuItem.Text = Strings.Menu_Themes;
    selectUIFontToolStripMenuItem.Text = Strings.Menu_SelectFont;
    languageMenuItem.Text = Strings.Menu_Language;

    helpToolStripMenuItem.Text = Strings.Menu_Help;
    siteToolStripMenuItem.Text = Strings.Menu_Site;
    checkForNewVersionToolStripMenuItem.Text = Strings.Menu_CheckUpdates;
    aboutToolStripMenuItem.Text = Strings.Menu_About;

    gbxOptions.Text = Strings.Group_Options;
    gbxAutoUpdate.Text = Strings.Group_AutoUpdate;
    gbStartup.Text = Strings.Group_BackgroundTasks;

    chkOffline.Text = Strings.Opt_OfflineMode;
    chkDownload.Text = Strings.Opt_DownloadCab;
    chkManual.Text = Strings.Opt_ManualDownloadInstall;
    chkOld.Text = Strings.Opt_IncludeSuperseded;
    chkMsUpd.Text = Strings.Opt_RegisterMicrosoftUpdate;
    chkAutoRestart.Text = Strings.Opt_AutoRestart;

    chkBlockMS.Text = Strings.Opt_BlockWuServers;
    chkDrivers.Text = Strings.Opt_IncludeDrivers;
    chkStore.Text = Strings.Opt_DisableStoreAutoUpdate;
    chkHideWU.Text = Strings.Opt_HideWuSettingsPage;
    chkDisableAU.Text = Strings.Opt_DisableFacilitators;
    radDefault.Text = Strings.Radio_AutoDefault;
    radDisable.Text = Strings.Radio_DisableAuto;
    radNotify.Text = Strings.Radio_NotifyOnly;
    radDownload.Text = Strings.Radio_DownloadOnly;
    radSchedule.Text = Strings.Radio_ScheduledInstall;

    lblSearch.Text = Strings.Label_SearchFilter;
    lblSupport.Text = Strings.Link_SupportUrl;
    chkGrupe.Text = Strings.Check_GroupUpdates;
    chkAll.Text = Strings.Check_SelectAll;

    updateView.Columns[0].Text = Strings.Col_Title;
    updateView.Columns[1].Text = Strings.Col_Category;
    updateView.Columns[2].Text = currentList == UpdateLists.UpdateHistory
        ? Strings.Col_ApplicationId
        : Strings.Col_KbArticle;
    updateView.Columns[3].Text = Strings.Col_Date;
    updateView.Columns[4].Text = Strings.Col_Size;
    updateView.Columns[5].Text = Strings.Col_State;

    // The item order is part of the persisted state, so the selection is restored after the refill.
    var suspend = mSuspendUpdate;
    mSuspendUpdate = true;
    ReplaceItems(dlAutoCheck, [
      Strings.AutoCheck_None, Strings.AutoCheck_Daily, Strings.AutoCheck_Weekly, Strings.AutoCheck_Monthly
    ]);
    ReplaceItems(dlShDay, [
      Strings.Day_Daily, Strings.Day_Sunday, Strings.Day_Monday, Strings.Day_Tuesday, Strings.Day_Wednesday,
      Strings.Day_Thursday, Strings.Day_Friday, Strings.Day_Saturday
    ]);
    ReplaceItems(cbRestartDelay, [
      Strings.RestartDelay_Immediately, Strings.RestartDelay_1Min, Strings.RestartDelay_2Min, Strings.RestartDelay_5Min,
      Strings.RestartDelay_10Min, Strings.RestartDelay_15Min, Strings.RestartDelay_30Min, Strings.RestartDelay_60Min
    ]);
    mSuspendUpdate = suspend;

    toolTip.SetToolTip(btnSearch, Strings.Tip_Search);
    toolTip.SetToolTip(btnInstall, Strings.Tip_Install);
    toolTip.SetToolTip(btnDownload, Strings.Tip_Download);
    toolTip.SetToolTip(btnHide, Strings.Tip_Hide);
    toolTip.SetToolTip(btnGetLink, Strings.Tip_GetLinks);
    toolTip.SetToolTip(btnUnInstall, Strings.Tip_Uninstall);
    toolTip.SetToolTip(btnCancel, Strings.Tip_Cancel);

    UpdateCounts();
    BuildToolsMenu();
    BuildTrayMenu();
    ReplaceContextMenu(logBox, BuildLogContextMenu());
    BuildLanguageMenu();
  }

  private static void ReplaceItems(ComboBox combo, object[] items) {
    var index = combo.SelectedIndex;
    combo.Items.Clear();
    combo.Items.AddRange(items);
    if (index >= 0 && index < items.Length)
      combo.SelectedIndex = index;
  }

  private ContextMenuStrip BuildLogContextMenu() {
    var cm = new ContextMenuStrip();
    cm.Items.Add(new ToolStripMenuItem(Strings.Menu_Copy, null, (s, ev) => {
      logBox.Copy();
    }));
    return cm;
  }

  private void BuildTrayMenu() {
    var menu = new ContextMenuStrip();
    menu.Items.Add(new ToolStripMenuItem(Strings.Menu_ShowHide, null, notifyIcon1_MouseDoubleClick));
    menu.Items.Add("-");
    menu.Items.Add(new ToolStripMenuItem(Strings.Menu_Site, null, siteToolStripMenuItem_Click));
    menu.Items.Add(new ToolStripMenuItem(Strings.Menu_CheckUpdates, null, checkForNewVersionToolStripMenuItem_Click));
    menu.Items.Add(new ToolStripMenuItem(Strings.Menu_About, null, aboutToolStripMenuItem_Click));
    menu.Items.Add("-");
    menu.Items.Add(new ToolStripMenuItem(Strings.Menu_Exit, null, menuExit_Click));

    // a context menu owns a window handle, so the previous one has to be released
    var previous = notifyIcon.ContextMenuStrip;
    notifyIcon.ContextMenuStrip = menu;
    previous?.Dispose();
  }

  /// <summary>
  ///     Replaces the menu with a fresh one and releases the old one, so switching the language
  ///     repeatedly does not keep the discarded context menus alive.
  /// </summary>
  private static void ReplaceContextMenu(Control owner, ContextMenuStrip menu) {
    var previous = owner.ContextMenuStrip;
    owner.ContextMenuStrip = menu;
    previous?.Dispose();
  }

  /// <summary>
  ///     Removes and disposes the items of a drop down, instead of dropping them for the
  ///     garbage collector while they are still attached to the menu.
  /// </summary>
  private static void ClearItems(ToolStripItemCollection items) {
    var old = items.Cast<ToolStripItem>().ToArray();
    items.Clear();
    foreach (var item in old)
      item.Dispose();
  }

  private void BuildLanguageMenu() {
    ClearItems(languageMenuItem.DropDownItems);
    foreach (var (id, name) in Localization.GetLanguages()) {
      var language = id;
      var item = new ToolStripRadioButtonMenuItem(name, null, (s, ev) => OnLanguageSelected(language)) {
        Checked = language == Localization.Setting
      };
      languageMenuItem.DropDownItems.Add(item);
    }
  }

  private void OnLanguageSelected(string id) {
    // rebuilding the list while an operation runs would fight with the result handler
    if (agent.IsBusy()) {
      MessageBox.Show(Strings.Msg_WaitForOperation, Updater.ApplicationTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
      return;
    }

    // LoadList() clears the view, so keep the selection and where the user was scrolled to
    var selected = updateView.SelectedIndices.Cast<int>().ToArray();
    var topIndex = updateView.TopItem?.Index ?? -1;
    var previous = Localization.Setting;

    try {
      SetConfig("Language", id);
      Localization.Apply(id);
      ApplyLocalization();
      LoadList();
    }
    catch (Exception ex) {
      AppLog.Line(Strings.Log_LanguageSwitchFailed, ex.Message);
      try {
        SetConfig("Language", previous);
        Localization.Apply(previous);
        ApplyLocalization();
        LoadList();
      }
      catch {
        // nothing else can be done here, the window simply keeps what it has
      }

      MessageBox.Show(Strings.Msg_LanguageSwitchFailed, Updater.ApplicationTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
      return;
    }

    if (topIndex >= 0 && topIndex < updateView.Items.Count)
      updateView.TopItem = updateView.Items[topIndex];
    foreach (var index in selected.Where(i => i < updateView.Items.Count))
      updateView.Items[index].Selected = true;
    if (selected.Length > 0)
      updateView.EnsureVisible(Math.Min(selected[0], updateView.Items.Count - 1));
  }

  #endregion

  private void checkForNewVersionToolStripMenuItem_Click(object sender, EventArgs e) {
    Updater.CheckForUpdates(Updater.CheckUpdatesMode.AllMessages);
  }

  private void aboutToolStripMenuItem_Click(object sender, EventArgs e) {
    Updater.ShowAbout();
  }

  private void LineLogger(object sender, AppLog.LogEventArgs args) {
    if (InvokeRequired) {
      PostToUi(() => LineLogger(sender, args));
      return;
    }

    Console.WriteLine(@"LOG: " + args.Message);
    logBox.AppendText(args.Message + Environment.NewLine);
    logBox.ScrollToCaret();
  }

  protected override void SetVisibleCore(bool value) {
    base.SetVisibleCore(allowShowDisplay ? value : allowShowDisplay);
  }

  private void OnTimedEvent(object source, EventArgs e) {
    var updateNow = false;
    if (notifyIcon.Visible) {
      var daysDue = GetAutoUpdateDue();
      if (daysDue != 0 && !agent.IsBusy() && !maintenanceRunning) {
        // ensure we only start a check when user is not doing anything
        var idleTime = OSHelper.GetIdleTime();
        if (idleDelay * 60 < idleTime) {
          // lastCheck only moves on success, so a failing check must not be retried on every tick.
          if (DateTime.Now >= nextAutoCheckAttempt && !resultShown) {
            nextAutoCheckAttempt = DateTime.Now.AddHours(1);
            AppLog.Line(Strings.Log_AutoSearchStart);
            updateNow = true;
          }
        }
        else if (daysDue > GetGraceDays()) {
          if (lastOverdueBalloon < DateTime.Now.AddHours(-4)) {
            lastOverdueBalloon = DateTime.Now;
            notifyIcon.ShowBalloonTip(int.MaxValue, Strings.Balloon_CheckUpdatesTitle,
              string.Format(Strings.Balloon_Overdue, Updater.ApplicationTitle, daysDue), ToolTipIcon.Warning);
          }
        }
      }

      if (agent.MPendingUpdates.Count > 0)
        if (lastNewUpdatesBalloon < DateTime.Now.AddHours(-4)) {
          lastNewUpdatesBalloon = DateTime.Now;
          notifyIcon.ShowBalloonTip(int.MaxValue, Strings.Balloon_NewUpdatesTitle,
              string.Format(Strings.Balloon_NewUpdates, Updater.ApplicationTitle,
                  agent.MPendingUpdates.Count,
                  string.Join(Environment.NewLine, agent.MPendingUpdates.Select(x => $"- {x.Title}"))),
              ToolTipIcon.Info);
        }
    }

    if ((doUpdate || updateNow) && agent.IsActive() && !maintenanceRunning) {
      autoSearchRunning = updateNow && !doUpdate;
      doUpdate = false;
      var ret = chkOffline.Checked
        ? agent.SearchForUpdates(chkDownload.Checked, chkOld.Checked)
        : agent.SearchForUpdates(dlSource.Text, chkOld.Checked);
      if (ret != WuAgent.RetCodes.InProgress) {
        ShowResult(WuAgent.AgentOperation.CheckingUpdates, ret, silent: autoSearchRunning);
        autoSearchRunning = false;
      }
    }

    if (bUpdateList) {
      bUpdateList = false;
      LoadList();
    }

    if (checkChecks)
      UpdateState();
  }

  private int GetAutoUpdateDue() {
    try {
      var nextUpdate = autoUpdate switch {
        AutoUpdateOptions.EveryDay => lastCheck.AddDays(1),
        AutoUpdateOptions.EveryWeek => lastCheck.AddDays(7),
        AutoUpdateOptions.EveryMonth => lastCheck.AddMonths(1),
        _ => DateTime.MaxValue
      };

      if (nextUpdate >= DateTime.Now)
        return 0;
      return (int)Math.Ceiling((DateTime.Now - nextUpdate).TotalDays);
    }
    catch {
      lastCheck = DateTime.Now;
      return 0;
    }
  }

  private int GetGraceDays() {
    return autoUpdate switch {
      AutoUpdateOptions.EveryMonth => 15,
      _ => 3,
    };
  }

  private void MainFormClosing(object sender, FormClosingEventArgs e) {
    // Only a user close goes to the tray; cancelling a shutdown or logoff would block Windows.
    if (!exiting && e.CloseReason == CloseReason.UserClosing && notifyIcon.Visible && allowShowDisplay) {
      e.Cancel = true;
      allowShowDisplay = false;
      Hide();
      return;
    }

    if (!exiting && e.CloseReason == CloseReason.UserClosing && !ConfirmExitWhileBusy()) {
      e.Cancel = true;
      return;
    }

    SavePosition();

    agent.Progress -= OnProgress;
    agent.UpdatesChanged -= OnUpdates;
    agent.Finished -= OnFinished;
    AppLog.Logger -= LineLogger;
  }

  private void notifyIcon1_MouseDoubleClick(object sender, EventArgs e) {
    if (allowShowDisplay) {
      allowShowDisplay = false;
      Hide();
    }
    else {
      allowShowDisplay = true;
      Show();
    }
  }

  private void LoadProviders(string source = null) {
    dlSource.Items.Clear();
    for (var i = 0; i < agent.MServiceList.Count; i++) {
      var service = agent.MServiceList[i];
      dlSource.Items.Add(service);

      if (source != null && service.Equals(source, StringComparison.CurrentCultureIgnoreCase))
        dlSource.SelectedIndex = i;
    }
  }

  private void UpdateCounts() {
    btnWinUpd.Text = string.Format(Strings.Count_WindowsUpdates, agent.MPendingUpdates.Count);
    btnInstalled.Text = string.Format(Strings.Count_InstalledUpdates, agent.MInstalledUpdates.Count);
    btnHidden.Text = string.Format(Strings.Count_HiddenUpdates, agent.MHiddenUpdates.Count);
    btnHistory.Text = string.Format(Strings.Count_UpdateHistory, agent.MUpdateHistory.Count);
  }

  private void LoadList() {
    ignoreChecks = true;
    updateView.CheckBoxes = currentList != UpdateLists.UpdateHistory;
    ignoreChecks = false;
    updateView.ForeColor = updateView.CheckBoxes && !agent.IsValid() ? Theme.Current.LineColor : Theme.Current.ForegroundColor;

    switch (currentList) {
      case UpdateLists.PendingUpdates:
        LoadList(agent.MPendingUpdates);
        break;
      case UpdateLists.InstalledUpdates:
        LoadList(agent.MInstalledUpdates);
        break;
      case UpdateLists.HiddenUpdates:
        LoadList(agent.MHiddenUpdates);
        break;
      case UpdateLists.UpdateHistory:
        LoadList(agent.MUpdateHistory);
        break;
    }
  }

  private void LoadList(List<MsUpdate> list) {
    var iniPath = Program.WrkPath + @"\Updates.ini";

    updateView.Items.Clear();
    List<ListViewItem> items = [];
    foreach (var update in list) {
      var state = "";
      switch (update.State) {
        case MsUpdate.UpdateState.History:
          state = (OperationResultCode) update.ResultCode switch {
            OperationResultCode.orcNotStarted => Strings.State_NotStarted,
            OperationResultCode.orcInProgress => Strings.State_InProgress,
            OperationResultCode.orcSucceeded => Strings.State_Succeeded,
            OperationResultCode.orcSucceededWithErrors => Strings.State_SucceededWithErrors,
            OperationResultCode.orcFailed => Strings.State_Failed,
            OperationResultCode.orcAborted => Strings.State_Aborted,
            _ => state
          };

          if (update.HResult != 0)
            state += " (0x" + string.Format("{0:X8}", update.HResult) + ")";
          break;

        default:
          if ((update.Attributes & (int)MsUpdate.UpdateAttr.Beta) != 0)
            state = Strings.State_Beta;

          if ((update.Attributes & (int)MsUpdate.UpdateAttr.Installed) != 0) {
            state += Strings.State_Installed;
            if ((update.Attributes & (int)MsUpdate.UpdateAttr.Uninstallable) != 0)
              state += Strings.State_Removable;
          }
          else if ((update.Attributes & (int)MsUpdate.UpdateAttr.Hidden) != 0) {
            state += Strings.State_Hidden;
            if ((update.Attributes & (int)MsUpdate.UpdateAttr.Downloaded) != 0)
              state += Strings.State_Downloaded;
          }
          else {
            if ((update.Attributes & (int)MsUpdate.UpdateAttr.Downloaded) != 0)
              state += Strings.State_Downloaded;
            else
              state += Strings.State_Pending;
            if ((update.Attributes & (int)MsUpdate.UpdateAttr.AutoSelect) != 0)
              state += Strings.State_AutoSelect;
            if ((update.Attributes & (int)MsUpdate.UpdateAttr.Mandatory) != 0)
              state += Strings.State_Mandatory;
          }

          if ((update.Attributes & (int)MsUpdate.UpdateAttr.Exclusive) != 0)
            state += Strings.State_Exclusive;

          if ((update.Attributes & (int)MsUpdate.UpdateAttr.Reboot) != 0)
            state += Strings.State_NeedsReboot;
          break;
      }

      string[] strings = [
        update.Title,
        update.Category,
        currentList == UpdateLists.UpdateHistory ? update.ApplicationId : update.Kb,
        update.Date.ToString(CultureInfo.CurrentCulture.DateTimeFormat.ShortDatePattern),
        FileOps.FormatSize(update.Size),
        state
      ];

      if (mSearchFilter != null) {
        var match = strings.Any(str => str.IndexOf(mSearchFilter, StringComparison.CurrentCultureIgnoreCase) != -1);
        if (!match)
          continue;
      }

      var item = new ListViewItem(strings);
      item.SubItems[3].Tag = update.Date;
      item.SubItems[4].Tag = update.Size;
      item.Tag = update;

      if (currentList == UpdateLists.PendingUpdates) {
        if (MiscFunc.ParseInt(Program.IniReadValue(update.Kb, "BlackList", "0", iniPath)) != 0)
          item.Font = new Font(item.Font.FontFamily, item.Font.Size, FontStyle.Strikeout);
        else if (MiscFunc.ParseInt(Program.IniReadValue(update.Kb, "Select", "0", iniPath)) != 0)
          item.Checked = true;
      }
      else if (currentList == UpdateLists.InstalledUpdates) {
        if (MiscFunc.ParseInt(Program.IniReadValue(update.Kb, "Remove", "0", iniPath)) != 0)
          item.Checked = true;
      }

      var colorStr = Program.IniReadValue(update.Kb, "Color", "", iniPath);
      if (colorStr.Length > 0) {
        var color = MiscFunc.ParseColor(colorStr);
        if (color != null)
          item.BackColor = (Color)color;
      }

      var lvg = updateView.Groups[update.Category];
      if (lvg == null) {
        lvg = updateView.Groups.Add(update.Category, update.Category);
        ListViewExtended.SetGrpState(lvg, ListViewGroupState.Collapsible);
      }

      item.Group = lvg;
      items.Add(item);
    }

    updateView.Items.AddRange(items.ToArray());
    StretchTitleColumn();

    // Note: this has caused issues in the past
    //updateView.SetGroupState(ListViewGroupState.Collapsible);
  }

  private List<MsUpdate> GetUpdates() {
    List<MsUpdate> updates = [];
    foreach (ListViewItem item in updateView.CheckedItems)
      updates.Add((MsUpdate)item.Tag);
    return updates;
  }

  private void SwitchList(UpdateLists list) {
    if (suspendChange)
      return;
    suspendChange = true;
    currentList = list;

    btnWinUpd.Checked = currentList == UpdateLists.PendingUpdates;
    btnInstalled.Checked = currentList == UpdateLists.InstalledUpdates;
    btnHidden.Checked = currentList == UpdateLists.HiddenUpdates;
    btnHistory.Checked = currentList == UpdateLists.UpdateHistory;

    suspendChange = false;

    updateView.Columns[2].Text = currentList == UpdateLists.UpdateHistory
        ? Strings.Col_ApplicationId
        : Strings.Col_KbArticle;

    LoadList();

    UpdateState();

    lblSupport.Visible = false;
  }

  private void UpdateState() {
    checkChecks = false;

    var isChecked = updateView.CheckedItems.Count > 0;

    var busy = agent.IsBusy();
    SetControlsState(!busy);

    var isValid = agent.IsValid();
    var isValid2 = isValid || chkManual.Checked;

    var admin = OSHelper.IsAdministrator() || !OSHelper.IsRunningAsUwp();

    var enable = agent.IsActive() && !busy;
    btnSearch.Enabled = enable;
    btnDownload.Enabled = isChecked && enable && isValid2 && currentList == UpdateLists.PendingUpdates;
    btnInstall.Enabled = isChecked && admin && enable && isValid2 && currentList == UpdateLists.PendingUpdates;
    btnUnInstall.Enabled = isChecked && admin && enable && currentList == UpdateLists.InstalledUpdates;
    btnHide.Enabled = isChecked && enable && isValid &&
                      (currentList == UpdateLists.PendingUpdates || currentList == UpdateLists.HiddenUpdates);
    btnGetLink.Enabled = isChecked && currentList != UpdateLists.UpdateHistory;
  }

  private void BuildToolsMenu() {
    ClearItems(toolsToolStripMenuItem.DropDownItems);
    wuauMenu = new ToolStripMenuItem(Strings.Menu_WuService, null, menuWuAu_Click);
    wuauMenu.Checked = agent.TestWuAuServ();
    toolsToolStripMenuItem.DropDownItems.Add(wuauMenu);
    toolsToolStripMenuItem.DropDownItems.Add("-");

    if (Directory.Exists(Program.GetToolsPath())) {
      foreach (var subDir in Directory.GetDirectories(Program.GetToolsPath())) {
        var iniName = Path.GetFileName(subDir);
        var iniPath = subDir + @"\" + iniName + ".ini";

        var toolMenu = new ToolStripMenuItem(Program.IniReadValue("Root", "Name", iniName, iniPath));
        var exec = Program.IniReadValue("Root", "Exec", "", iniPath);
        var silent = MiscFunc.ParseInt(Program.IniReadValue("Root", "Silent", "0", iniPath)) != 0;
        if (exec.Length > 0) {
          toolMenu.Click += delegate (object sender, EventArgs e) {
            menuExec_Click(sender, e, exec, subDir, silent);
          };
        }
        else {
          var count = MiscFunc.ParseInt(Program.IniReadValue("Root", "Entries", "", iniPath), 99);
          for (var i = 1; i <= count; i++) {
            var name = Program.IniReadValue("Entry" + i, "Name", "", iniPath);
            if (name.Length == 0) {
              if (count != 99)
                continue;
              break;
            }

            var subMenu = new ToolStripMenuItem(name);
            var entryExec = Program.IniReadValue("Entry" + i, "Exec", "", iniPath);
            var entrySilent = MiscFunc.ParseInt(Program.IniReadValue("Entry" + i, "Silent", "0", iniPath)) != 0;
            subMenu.Click += delegate (object sender, EventArgs e) {
              menuExec_Click(sender, e, entryExec, subDir, entrySilent);
            };

            toolMenu.DropDownItems.Add(subMenu);
          }
        }

        toolsToolStripMenuItem.DropDownItems.Add(toolMenu);
      }

      toolsToolStripMenuItem.DropDownItems.Add("-");
    }

    toolsToolStripMenuItem.DropDownItems.Add(new ToolStripMenuItem(Strings.Menu_Refresh, null, menuRefresh_Click));
  }

  private void menuExec_Click(object sender, EventArgs e, string exec, string dir, bool silent = false) {
    // The tool definition may have been planted by a non-administrator, so show what is about to run elevated.
    if (OSHelper.IsAdministrator() && Program.IsAppDirWritableByUsers() &&
        MessageBox.Show(string.Format(Strings.Msg_ToolElevatedConfirm, exec),
          Updater.ApplicationTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
      return;
    var startInfo = Program.PrepExec(exec, silent);
    startInfo.WorkingDirectory = dir;
    if (!Program.DoExec(startInfo))
      MessageBox.Show(Strings.Msg_ToolStartFailed, Updater.ApplicationTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
  }

  private void menuExit_Click(object sender, EventArgs e) {
    if (ConfirmExitWhileBusy())
      ExitApplication();
  }

  // Updater raises its callbacks from a timer thread.
  private DialogResult ShowOnUiThread(Func<DialogResult> show) {
    try {
      if (IsDisposed || !IsHandleCreated)
        return DialogResult.Cancel;
      return InvokeRequired ? (DialogResult)Invoke(show) : show();
    }
    catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) {
      return DialogResult.Cancel; // the form was closed in the meantime
    }
  }

  // Background tasks may still report back while the form is being closed.
  private void PostToUi(Action action) {
    try {
      if (!IsDisposed && IsHandleCreated)
        BeginInvoke(action);
    }
    catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) {
      // the form is closing
    }
  }

  private bool ConfirmExitWhileBusy() {
    // Maintenance tasks cannot be cancelled; exiting in the middle of the cache cleanup leaves the Windows
    // Update service stopped.
    if (maintenanceRunning)
      return MessageBox.Show(Strings.Msg_CacheCleanupRunning, Updater.ApplicationTitle,
          MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    if (!agent.IsBusy())
      return true;
    if (MessageBox.Show(Strings.Msg_OperationInProgressExit, Updater.ApplicationTitle,
          MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
      return false;
    agent.CancelOperations();
    return true;
  }

  private void ExitApplication() {
    if (InvokeRequired) {
      try {
        if (!IsDisposed && IsHandleCreated)
          Invoke(new Action(ExitApplication));
      }
      catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) {
        // the form is already closing
      }
      return;
    }
    if (exiting)
      return;
    exiting = true;
    Visible = false;
    notifyIcon.Visible = false;
    notifyIcon.Dispose();
    mTimer.Enabled = false;
    mTimer.Dispose();
    Application.Exit();
  }

  private void menuClean_Click(object sender, EventArgs e) {
    if (!OSHelper.IsAdministrator()) {
      MessageBox.Show(Strings.Msg_AdminRequiredCleanCache, Updater.ApplicationTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
      return;
    }

    maintenanceRunning = true;
    SetControlsState(false, Strings.Log_CleaningCache);
    // Same as the Windows Update Service menu: drop the agent session before the service is stopped.
    agent.UnInit();
    Task.Run(CleanCache);
  }

  private Task CleanCache() {
    var cachePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SoftwareDistribution", "Download");
    long freedBytes = 0;
    var failedFiles = 0;
    // The service keeps files of pending downloads open, so it is stopped while the cache is cleaned.
    using var service = new ServiceController("wuauserv");
    var serviceStopped = false;
    try {
      if (service.Status != ServiceControllerStatus.Stopped) {
        service.Stop();
        service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
        serviceStopped = true;
      }
      if (Directory.Exists(cachePath)) {
        foreach (var file in Directory.GetFiles(cachePath, "*", SearchOption.AllDirectories)) {
          var fileSize = new FileInfo(file).Length;
          if (FileOps.DeleteFile(file))
            freedBytes += fileSize;
          else
            failedFiles++;
        }
        foreach (var dir in Directory.GetDirectories(cachePath, "*", SearchOption.TopDirectoryOnly)) {
          FileOps.SafeDeleteFolder(dir);
        }
        FileOps.SafeDeleteFolder(cachePath);
      }
    }
    catch (Exception ex) {
      LineLogger(null, new AppLog.LogEventArgs(string.Format(Strings.Log_CacheCleanError, ex.Message)));
    }
    finally {
      try {
        if (serviceStopped)
          service.Start();
      }
      catch (Exception ex) {
        LineLogger(null, new AppLog.LogEventArgs(string.Format(Strings.Log_WuServiceRestartError, ex.Message)));
      }
    }

    PostToUi(() => {
      agent.Init();
      LoadProviders(dlSource.Text);
      maintenanceRunning = false;
      UpdateState();
    });
    SetControlsState(true);
    LineLogger(null, new AppLog.LogEventArgs(failedFiles == 0
        ? string.Format(Strings.Log_CacheCleaned, FileOps.FormatSize(freedBytes))
        : string.Format(Strings.Log_CachePartiallyCleaned, FileOps.FormatSize(freedBytes), failedFiles)));
    return Task.CompletedTask;
  }

  private void menuOptimize_Click(object sender, EventArgs e) {
    if (MessageBox.Show(Strings.Msg_OptimizeConfirm,
          Updater.ApplicationTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
      return;
    maintenanceRunning = true;
    SetControlsState(false, Strings.Log_KernelOptimization);
    Task.Run(OptimizeKernel);
  }

  private async Task OptimizeKernel() {
    try {
      var script = @"@echo off
DISM.exe /Online /Set-ReservedStorageState /State:Disabled
Dism.exe /online /cleanup-image /StartComponentCleanup
compact.exe /CompactOS:always";
      var result = await ProcessManager.ExecuteScript(script, Environment.SystemDirectory, onOutput: message => {
        LineLogger(null, new AppLog.LogEventArgs(message));
      });
    }
    catch (Exception ex) {
      LineLogger(null, new AppLog.LogEventArgs(string.Format(Strings.Log_OptimizeError, ex.Message)));
    }
    LineLogger(null, new AppLog.LogEventArgs(Strings.Log_OptimizeFinished));
    PostToUi(() => maintenanceRunning = false);
    SetControlsState(true);
  }

  private void restoreDefaults_Click(object sender, EventArgs e) {
    if (MessageBox.Show(Strings.Msg_RestoreDefaultsConfirm,
          Updater.ApplicationTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
      return;

    chkOffline.Checked = false;
    chkDownload.Checked = true;
    chkManual.Checked = false;
    chkOld.Checked = false;
    chkMsUpd.Checked = false;
    chkBlockMS.Checked = false;

    chkDisableAU.Checked = false;
    radDefault.Checked = true;

    chkHideWU.Checked = false;
    chkStore.Checked = false;
    chkDrivers.Checked = true;

    dlAutoCheck.SelectedIndex = 0;

    MessageBox.Show(Strings.Msg_DefaultsRestored, Updater.ApplicationTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
  }

  private void SetControlsState(bool enabled, string status = null) {
    if (InvokeRequired) {
      PostToUi(() => SetControlsState(enabled, status));
      return;
    }

    if (!enabled) {
      progTotal.Style = ProgressBarStyle.Marquee;
      progTotal.MarqueeAnimationSpeed = 30;
    }
    if (!string.IsNullOrEmpty(status))
      lblStatus.Text = status;
    panStatus.Visible = !enabled;
    panControls.Enabled = enabled;
    panOperations.Enabled = enabled;
    cleanToolStripMenuItem.Enabled = enabled;
    optimizeToolStripMenuItem.Enabled = enabled;
    restoreDefaultsToolStripMenuItem.Enabled = enabled;
  }

  private void menuWuAu_Click(object sender, EventArgs e) {
    if (agent.IsBusy()) {
      MessageBox.Show(Strings.Msg_WaitForOperation, Updater.ApplicationTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
      return;
    }

    if (!wuauMenu.Checked) {
      agent.EnableWuAuServ();
      agent.Init();
      LoadProviders(dlSource.Text);
    }
    else {
      agent.UnInit();
      agent.EnableWuAuServ(false);
    }

    wuauMenu.Checked = agent.TestWuAuServ();
    UpdateState();
  }

  private void menuRefresh_Click(object sender, EventArgs e) {
    BuildToolsMenu();
  }

  private void btnWinUpd_CheckedChanged(object sender, EventArgs e) {
    SwitchList(UpdateLists.PendingUpdates);
  }

  private void btnInstalled_CheckedChanged(object sender, EventArgs e) {
    SwitchList(UpdateLists.InstalledUpdates);
  }

  private void btnHidden_CheckedChanged(object sender, EventArgs e) {
    SwitchList(UpdateLists.HiddenUpdates);
  }

  private void btnHistory_CheckedChanged(object sender, EventArgs e) {
    if (agent.IsActive())
      agent.UpdateHistory();
    SwitchList(UpdateLists.UpdateHistory);
  }

  private void btnSearch_Click(object sender, EventArgs e) {
    if (!agent.IsActive() || agent.IsBusy())
      return;
    var ret = chkOffline.Checked
      ? agent.SearchForUpdates(chkDownload.Checked, chkOld.Checked)
      : agent.SearchForUpdates(dlSource.Text, chkOld.Checked);
    ShowResult(WuAgent.AgentOperation.CheckingUpdates, ret);
  }

  private void btnDownload_Click(object sender, EventArgs e) {
    if (!chkManual.Checked && !OSHelper.IsAdministrator()) {
      MessageBox.Show(Strings.Msg_AdminRequiredDownload, Updater.ApplicationTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
      return;
    }

    if (!agent.IsActive() || agent.IsBusy())
      return;
    var ret = chkManual.Checked
      ? agent.DownloadUpdatesManually(GetUpdates())
      : agent.DownloadUpdates(GetUpdates());
    ShowResult(WuAgent.AgentOperation.DownloadingUpdates, ret);
  }

  private void btnInstall_Click(object sender, EventArgs e) {
    if (!OSHelper.IsAdministrator()) {
      MessageBox.Show(Strings.Msg_AdminRequiredInstall, Updater.ApplicationTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
      return;
    }

    if (!agent.IsActive() || agent.IsBusy())
      return;
    var ret = chkManual.Checked
      ? agent.DownloadUpdatesManually(GetUpdates(), true)
      : agent.DownloadUpdates(GetUpdates(), true);
    ShowResult(WuAgent.AgentOperation.InstallingUpdates, ret);
  }

  private void btnUnInstall_Click(object sender, EventArgs e) {
    if (!OSHelper.IsAdministrator()) {
      MessageBox.Show(Strings.Msg_AdminRequiredRemove, Updater.ApplicationTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
      return;
    }

    if (!agent.IsActive() || agent.IsBusy())
      return;
    var ret = agent.UnInstallUpdatesManually(GetUpdates());
    ShowResult(WuAgent.AgentOperation.RemovingUpdates, ret);
  }

  private void btnHide_Click(object sender, EventArgs e) {
    if (!agent.IsActive() || agent.IsBusy())
      return;
    switch (currentList) {
      case UpdateLists.PendingUpdates:
        agent.HideUpdates(GetUpdates(), true);
        break;
      case UpdateLists.HiddenUpdates:
        agent.HideUpdates(GetUpdates(), false);
        break;
    }
  }

  private void btnGetLink_Click(object sender, EventArgs e) {
    var links = "";
    foreach (var update in GetUpdates()) {
      links += update.Title + "\r\n";
      foreach (var url in update.Downloads)
        links += url + "\r\n";
      links += "\r\n";
    }

    if (links.Length != 0) {
      Clipboard.SetText(links);
      AppLog.Line(Strings.Log_LinksCopied);
    }
    else {
      AppLog.Line(Strings.Log_NoUpdatesSelected);
    }
  }

  private void btnCancel_Click(object sender, EventArgs e) {
    agent.CancelOperations();
  }

  private static string GetOpStr(WuAgent.AgentOperation op) {
    return op switch {
      WuAgent.AgentOperation.CheckingUpdates => Strings.Op_CheckingUpdates,
      WuAgent.AgentOperation.PreparingCheck => Strings.Op_PreparingCheck,
      WuAgent.AgentOperation.PreparingUpdates or WuAgent.AgentOperation.DownloadingUpdates => Strings.Op_DownloadingUpdates,
      WuAgent.AgentOperation.InstallingUpdates => Strings.Op_InstallingUpdates,
      WuAgent.AgentOperation.RemovingUpdates => Strings.Op_RemovingUpdates,
      WuAgent.AgentOperation.CancelingOperation => Strings.Op_CancelingOperation,
      _ => Strings.Op_Unknown
    };
  }

  private void OnProgress(object sender, WuAgent.ProgressArgs args) {
    var status = GetOpStr(agent.CurOperation());

    if (args.TotalCount == -1) {
      progTotal.Style = ProgressBarStyle.Marquee;
      progTotal.MarqueeAnimationSpeed = 30;
      status += "...";
    }
    else {
      progTotal.Style = ProgressBarStyle.Continuous;
      progTotal.MarqueeAnimationSpeed = 0;

      if (args.TotalPercent >= 0 && args.TotalPercent <= 100)
        progTotal.Value = args.TotalPercent;

      if (args.TotalCount > 1)
        status += " " + args.CurrentIndex + "/" + args.TotalCount + " ";

      //if (args.UpdatePercent != 0)
      //    Status += " " + args.UpdatePercent + "%";
    }

    lblStatus.Text = status;
    toolTip.SetToolTip(lblStatus, args.Info);

    UpdateState();
  }

  private void OnUpdates(object sender, WuAgent.UpdatesArgs args) {
    UpdateCounts();
    if (args.Found) // if (agent.CurOperation() == WuAgent.AgentOperation.CheckingUpdates)
    {
      lastCheck = DateTime.Now;
      SetConfig("LastCheck", lastCheck.ToString(CultureInfo.InvariantCulture));
      SwitchList(UpdateLists.PendingUpdates);
    }
    else {
      LoadList();

      if (MiscFunc.ParseInt(Program.IniReadValue("Options", "Refresh", "0")) == 1 &&
          (agent.CurOperation() == WuAgent.AgentOperation.InstallingUpdates ||
           agent.CurOperation() == WuAgent.AgentOperation.RemovingUpdates))
        doUpdate = true;
    }
  }

  private void OnFinished(object sender, WuAgent.FinishedArgs args) {
    UpdateState();
    lblStatus.Text = "";
    toolTip.SetToolTip(lblStatus, "");

    var silent = autoSearchRunning;
    autoSearchRunning = false;
    ShowResult(args.Op, args.Ret, args.RebootNeeded, silent);
  }

  private void ShowResult(WuAgent.AgentOperation op, WuAgent.RetCodes ret, bool reboot = false, bool silent = false) {
    // An operation that failed to start raises no Finished event, so refresh the busy state here.
    UpdateState();

    if (op == WuAgent.AgentOperation.DownloadingUpdates && chkManual.Checked) {
      if (ret == WuAgent.RetCodes.Success) {
        MessageBox.Show(string.Format(Strings.Msg_ManualDownloadDone, agent.DlPath), Updater.ApplicationTitle, MessageBoxButtons.OK,
            MessageBoxIcon.Information);
        return;
      }

      if (ret == WuAgent.RetCodes.DownloadFailed) {
        MessageBox.Show(string.Format(Strings.Msg_ManualDownloadPartial, agent.DlPath), Updater.ApplicationTitle, MessageBoxButtons.OK,
            MessageBoxIcon.Exclamation);
        return;
      }
    }

    if (op == WuAgent.AgentOperation.InstallingUpdates && reboot) {
      if (ret == WuAgent.RetCodes.Success) {
        int autoRestartDelayMinutes = GetSelectedRestartDelayMinutes();
        if (chkAutoRestart.Checked && ScheduleAutoRestart(autoRestartDelayMinutes)) {
          if (autoRestartDelayMinutes > 0) {
            var restartTime = DateTime.Now.AddMinutes(autoRestartDelayMinutes);
            if (MessageBox.Show(string.Format(Strings.Msg_RebootScheduled, restartTime.ToString("T")),
                  Updater.ApplicationTitle, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) ==
                DialogResult.Cancel) {
              ScheduleAutoRestart(0, true);
            };
          }
          return;
        }
        MessageBox.Show(Strings.Msg_RebootRequired, Updater.ApplicationTitle, MessageBoxButtons.OK,
            MessageBoxIcon.Information);
        return;
      }

      if (ret == WuAgent.RetCodes.InstallFailed) {
        MessageBox.Show(Strings.Msg_InstallFailedReboot, Updater.ApplicationTitle, MessageBoxButtons.OK,
            MessageBoxIcon.Exclamation);
        return;
      }
    }

    var status = "";
    switch (ret) {
      case WuAgent.RetCodes.Success:
      case WuAgent.RetCodes.Aborted:
      case WuAgent.RetCodes.InProgress: return;
      case WuAgent.RetCodes.AccessError:
        status = Strings.Result_AccessError;
        break;
      case WuAgent.RetCodes.Busy:
        status = Strings.Result_Busy;
        break;
      case WuAgent.RetCodes.DownloadFailed:
        status = Strings.Result_DownloadFailed;
        break;
      case WuAgent.RetCodes.InstallFailed:
        status = Strings.Result_InstallFailed;
        break;
      case WuAgent.RetCodes.NoUpdated:
        status = Strings.Result_NoUpdates;
        break;
      case WuAgent.RetCodes.InternalError:
        status = Strings.Result_InternalError;
        break;
      case WuAgent.RetCodes.FileNotFound:
        status = Strings.Result_FileNotFound;
        break;
    }

    var action = GetOpStr(op);

    // Background checks are retried later and reported by the overdue balloon, so do not pop up dialogs.
    if (silent) {
      AppLog.Line(Strings.Log_AutoOperationFailed, action.ToLowerInvariant(), status);
      return;
    }

    resultShown = true;
    MessageBox.Show(string.Format(Strings.Msg_OperationFailed, action, status), Updater.ApplicationTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
    resultShown = false;
  }

  private void dlSource_SelectedIndexChanged(object sender, EventArgs e) {
    SetConfig("Source", dlSource.Text);
  }

  private void chkOffline_CheckedChanged(object sender, EventArgs e) {
    dlSource.Enabled = !chkOffline.Checked;
    chkDownload.Enabled = chkOffline.Checked;

    SetConfig("Offline", chkOffline.Checked ? "1" : "0");
  }

  private void chkDownload_CheckedChanged(object sender, EventArgs e) {
    SetConfig("Download", chkDownload.Checked ? "1" : "0");
  }

  private void chkOld_CheckedChanged(object sender, EventArgs e) {
    SetConfig("IncludeOld", chkOld.Checked ? "1" : "0");
  }

  private void chkDrivers_CheckStateChanged(object sender, EventArgs e) {
    if (mSuspendUpdate)
      return;
    Gpo.ConfigDriverAu((int)chkDrivers.CheckState);
  }

  private void dlShDay_SelectedIndexChanged(object sender, EventArgs e) {
    if (mSuspendUpdate)
      return;
    Gpo.ConfigAu(Gpo.AuOptions.Scheduled, dlShDay.SelectedIndex, dlShTime.SelectedIndex);
  }

  private void dlShTime_SelectedIndexChanged(object sender, EventArgs e) {
    if (mSuspendUpdate)
      return;
    Gpo.ConfigAu(Gpo.AuOptions.Scheduled, dlShDay.SelectedIndex, dlShTime.SelectedIndex);
  }

  private void radGPO_CheckedChanged(object sender, EventArgs e) {
    dlShDay.Enabled = dlShTime.Enabled = radSchedule.Checked;

    if (radDisable.Checked)
      switch (mGpoRespect) {
        case Gpo.Respect.Partial:
          if (chkBlockMS.Checked) {
            chkDisableAU.Enabled = true;
            break;
          }

          goto case Gpo.Respect.None;
        case Gpo.Respect.None:
          chkDisableAU.Enabled = false;
          chkDisableAU.Checked = true;
          break;
        case Gpo.Respect.Full: // we can do whatever we want
          chkDisableAU.Enabled = mWinVersion >= 10;
          break;
      }
    else
      chkDisableAU.Enabled = false;

    if (mSuspendUpdate)
      return;

    if (radDisable.Checked) {
      if (chkDisableAU.Checked) {
        var test = Gpo.GetDisableAu();
        Gpo.DisableAu(true);
        if (!test)
          MessageBox.Show(Strings.Msg_RebootNeededForConfig, Updater.ApplicationTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
      }

      Gpo.ConfigAu(Gpo.AuOptions.Disabled);
    }
    else {
      chkDisableAU.Checked = false; // Note: this triggers chkDisableAU_CheckedChanged

      if (radNotify.Checked)
        Gpo.ConfigAu(Gpo.AuOptions.Notification);
      else if (radDownload.Checked)
        Gpo.ConfigAu(Gpo.AuOptions.Download);
      else if (radSchedule.Checked)
        Gpo.ConfigAu(Gpo.AuOptions.Scheduled, dlShDay.SelectedIndex, dlShTime.SelectedIndex);
      else //if (radDefault.Checked)
        Gpo.ConfigAu(Gpo.AuOptions.Default);
    }
  }

  private void chkBlockMS_CheckedChanged(object sender, EventArgs e) {
    if (mSuspendUpdate)
      return;

    if (radDisable.Checked && mGpoRespect == Gpo.Respect.Partial) {
      if (chkBlockMS.Checked) {
        chkDisableAU.Enabled = true;
      }
      else {
        if (!chkDisableAU.Checked)
          switch (MessageBox.Show(Strings.Msg_GpoNotRespected, Updater.ApplicationTitle, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning)) {
            case DialogResult.Yes:
              chkDisableAU.Checked = true; // Note: this triggers chkDisableAU_CheckedChanged
              break;
            case DialogResult.No:
              radDefault.Checked = true;
              break;
            case DialogResult.Cancel:
              mSuspendUpdate = true;
              chkBlockMS.Checked = true;
              mSuspendUpdate = false;
              return;
          }

        chkDisableAU.Enabled = false;
      }
    }

    Gpo.BlockMs(chkBlockMS.Checked);
  }

  private void chkDisableAU_CheckedChanged(object sender, EventArgs e) {
    if (chkDisableAU.Checked) {
      chkHideWU.Checked = true;
      chkHideWU.Enabled = false;
    }
    else {
      //chkHideWU.Checked = false;
      chkHideWU.Enabled = true;
    }

    if (mSuspendUpdate)
      return;
    var test = Gpo.GetDisableAu();
    Gpo.DisableAu(chkDisableAU.Checked);
    if (test != chkDisableAU.Checked)
      MessageBox.Show(Strings.Msg_RebootNeededForConfig, Updater.ApplicationTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
  }

  private static bool ConfirmElevatedStart(string feature) {
    if (!Program.IsAppDirWritableByUsers())
      return true;
    return MessageBox.Show(string.Format(Strings.Msg_ConfirmElevatedStart, feature),
        Updater.ApplicationTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
  }

  private void chkAutoRun_CheckedChanged(object sender, EventArgs e) {
    // Elevated auto-start uses a highest-privilege logon task, which carries the same risk as the UAC skip task.
    if (!mSuspendUpdate && !chkAutoRun.Checked && !OSHelper.IsRunningAsUwp() && OSHelper.IsAdministrator() &&
        !ConfirmElevatedStart(Strings.Word_AutoStart))
      return;
    chkAutoRun.Checked = !chkAutoRun.Checked;
    notifyIcon.Visible = dlAutoCheck.Enabled = chkAutoRun.Checked;
    autoUpdate = chkAutoRun.Checked ? (AutoUpdateOptions)dlAutoCheck.SelectedIndex : AutoUpdateOptions.No;
    if (mSuspendUpdate)
      return;
    if (chkAutoRun.CheckState == CheckState.Indeterminate)
      return;
    if (OSHelper.IsRunningAsUwp()) {
      if (chkAutoRun.CheckState == CheckState.Checked) {
        mSuspendUpdate = true;
        chkAutoRun.CheckState = CheckState.Indeterminate;
        mSuspendUpdate = false;
      }

      return;
    }

    if (Program.AutoStart(chkAutoRun.Checked))
      return;

    chkAutoRun.Checked = !chkAutoRun.Checked;
    notifyIcon.Visible = dlAutoCheck.Enabled = chkAutoRun.Checked;
    autoUpdate = chkAutoRun.Checked ? (AutoUpdateOptions)dlAutoCheck.SelectedIndex : AutoUpdateOptions.No;
    MessageBox.Show(Strings.Msg_AutoStartFailed, Updater.ApplicationTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
  }

  private void chkLoadLists_Click(object sender, EventArgs e) {
    agent.RestoreLists = !agent.RestoreLists;
    chkLoadLists.Checked = agent.RestoreLists;
  }

  private void chkAutoUpdateApp_Click(object sender, EventArgs e) {
    Updater.AutoUpdate = !Updater.AutoUpdate;
    chkAutoUpdateApp.Checked = Updater.AutoUpdate;
    SetConfig("AppAutoUpdate", Updater.AutoUpdate ? "1" : "0");
  }

  private void dlAutoCheck_SelectedIndexChanged(object sender, EventArgs e) {
    if (mSuspendUpdate)
      return;
    SetConfig("AutoUpdate", dlAutoCheck.SelectedIndex.ToString());
    autoUpdate = (AutoUpdateOptions)dlAutoCheck.SelectedIndex;
  }

  private void chkNoUAC_CheckedChanged(object sender, EventArgs e) {
    if (mSuspendUpdate)
      return;
    var newChecked = !chkNoUAC.Checked;
    if (newChecked && !ConfirmElevatedStart(Strings.Word_FeatureUacTask))
      return;
    if (Program.SkipUacEnable(newChecked))
      chkNoUAC.Checked = newChecked;
    else
      AppLog.Line(Strings.Log_UacTaskFailed, newChecked ? Strings.Word_Enable : Strings.Word_Disable);
  }

  private void chkMsUpd_CheckedChanged(object sender, EventArgs e) {
    if (mSuspendUpdate)
      return;
    var source = dlSource.Text;
    if (!agent.EnableService(WuAgent.MsUpdGuid, chkMsUpd.Checked)) {
      mSuspendUpdate = true;
      chkMsUpd.Checked = agent.TestService(WuAgent.MsUpdGuid);
      mSuspendUpdate = false;
      MessageBox.Show(Strings.Msg_MsUpdateServiceFailed, Updater.ApplicationTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
    LoadProviders(source);
  }

  private void chkManual_CheckedChanged(object sender, EventArgs e) {
    UpdateState();
    SetConfig("Manual", chkManual.Checked ? "1" : "0");
  }

  private void chkAutoRestart_CheckedChanged(object sender, EventArgs e) {
    SetConfig("AutoRestartAfterInstall", chkAutoRestart.Checked ? "1" : "0");
    UpdateAutoRestartControls();
  }

  private void cbRestartDelay_SelectedIndexChanged(object sender, EventArgs e) {
    SetConfig("AutoRestartDelay", GetSelectedRestartDelayMinutes().ToString());
  }

  private void chkHideWU_CheckedChanged(object sender, EventArgs e) {
    if (mSuspendUpdate)
      return;
    Gpo.HideUpdatePage(chkHideWU.Checked);
  }

  private void chkStore_CheckedChanged(object sender, EventArgs e) {
    if (mSuspendUpdate)
      return;
    Gpo.SetStoreAu(chkStore.Checked);
  }

  private void updateView_SelectedIndexChanged(object sender, EventArgs e) {
    lblSupport.Visible = false;
    if (updateView.SelectedItems.Count != 1) return;
    var update = (MsUpdate)updateView.SelectedItems[0].Tag;
    if (!update.HasKb) return;
    lblSupport.Links[0].LinkData = "https://support.microsoft.com/help/" + update.Kb.Substring(2);
    lblSupport.Links[0].Visited = false;
    lblSupport.Visible = true;
    toolTip.SetToolTip(lblSupport, lblSupport.Links[0].LinkData.ToString());
  }

  private void lblSupport_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e) {
    if (e.Link.LinkData is string target) {
      Process.Start(new ProcessStartInfo {
        FileName = target,
        UseShellExecute = true,
      });
    }
  }

  private void UpdateAutoRestartControls() {
    cbRestartDelay.Enabled = chkAutoRestart.Checked;
  }

  private int GetRestartDelayIndex(int minutes) {
    return minutes switch {
      1 => 1,
      2 => 2,
      5 => 3,
      10 => 4,
      15 => 5,
      30 => 6,
      60 => 7,
      _ => 0
    };
  }

  private int GetSelectedRestartDelayMinutes() {
    return cbRestartDelay.SelectedIndex switch {
      1 => 1,
      2 => 2,
      3 => 5,
      4 => 10,
      5 => 15,
      6 => 30,
      7 => 60,
      _ => 0
    };
  }

  private static bool ScheduleAutoRestart(int delayMinutes, bool cancel = false) {
    var delaySeconds = delayMinutes * 60;
    var arguments = cancel ? "/a" : $"/r /t {delaySeconds} /f";
    try {
      using var p = Process.Start(new ProcessStartInfo {
        FileName = Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\shutdown.exe"),
        Arguments = arguments,
        UseShellExecute = false,
        CreateNoWindow = true
      });
      if (p != null && p.WaitForExit(5000) && p.ExitCode == 0) {
        AppLog.Line(cancel
          ? Strings.Log_RestartCancelled
          : Strings.Log_RestartScheduled,
          delayMinutes);
        return true;
      }
      AppLog.Line(Strings.Log_RestartFailed, cancel ? Strings.Word_Cancel : Strings.Word_Schedule);
    }
    catch (Exception ex) {
      AppLog.Line(Strings.Log_RestartFailedDetails, cancel ? Strings.Word_Cancel : Strings.Word_Schedule, ex.Message);
      MessageBox.Show(string.Format(cancel ? Strings.Msg_AutoRestartCancelFailed : Strings.Msg_AutoRestartScheduleFailed, ex.Message), Updater.ApplicationTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
    return false;
  }

  private string GetConfig(string name, string def = "") {
    return Program.IniReadValue("Options", name, def);
  }

  private void SetConfig(string name, string value) {
    if (mSuspendUpdate)
      return;
    Program.IniWriteValue("Options", name, value);
  }

  private void notifyIcon_BalloonTipClicked(object sender, EventArgs e) {
    if (!allowShowDisplay) {
      allowShowDisplay = true;
      Show();
    }

    if (WindowState == FormWindowState.Minimized)
      WindowState = FormWindowState.Normal;
    WinApiHelper.SetForegroundWindow(Handle);
  }

  private void updateView_ColumnClick(object sender, ColumnClickEventArgs e) {
    updateView.ListViewItemSorter ??= new ListViewItemComparer();
    ((ListViewItemComparer)updateView.ListViewItemSorter).Update(e.Column);
    updateView.Sort();
  }

  protected override bool ProcessCmdKey(ref Message msg, Keys keyData) {
    switch (keyData) {
      case Keys.Control | Keys.F:
        txtFilter.SelectAll();
        txtFilter.Focus();
        return true;
      case Keys.Control | Keys.C when updateView.Focused: {
        var info = "";
        foreach (ListViewItem item in updateView.SelectedItems) {
          if (info.Length != 0)
            info += "\r\n";
          info += item.Text;
          for (var i = 1; i < item.SubItems.Count; i++)
            info += "; " + item.SubItems[i].Text;
        }

        if (info.Length != 0)
          Clipboard.SetText(info);
        return true;
      }
      default:
        return base.ProcessCmdKey(ref msg, keyData);
    }
  }

  private void btnSearchOff_Click(object sender, EventArgs e) {
    mSearchFilter = null;
    LoadList();
  }

  private void txtFilter_TextChanged(object sender, EventArgs e) {
    mSearchFilter = txtFilter.Text;
    bUpdateList = true;
  }

  private void chkGrupe_CheckedChanged(object sender, EventArgs e) {
    if (mSuspendUpdate)
      return;

    updateView.ShowGroups = chkGrupe.Checked;
    SetConfig("GroupUpdates", chkGrupe.Checked ? "1" : "0");
  }

  private void chkAll_CheckedChanged(object sender, EventArgs e) {
    if (ignoreChecks)
      return;

    ignoreChecks = true;

    foreach (ListViewItem item in updateView.Items)
      item.Checked = chkAll.Checked;

    ignoreChecks = false;

    checkChecks = true;
  }

  private void updateView_ItemChecked(object sender, ItemCheckedEventArgs e) {
    if (ignoreChecks)
      return;

    ignoreChecks = true;

    if (updateView.CheckedItems.Count == 0)
      chkAll.CheckState = CheckState.Unchecked;
    else if (updateView.CheckedItems.Count == updateView.Items.Count)
      chkAll.CheckState = CheckState.Checked;
    else
      chkAll.CheckState = CheckState.Indeterminate;

    ignoreChecks = false;

    checkChecks = true;
  }

  private enum AutoUpdateOptions {
    No = 0,
    EveryDay,
    EveryWeek,
    EveryMonth
  }

  private enum UpdateLists {
    PendingUpdates,
    InstalledUpdates,
    HiddenUpdates,
    UpdateHistory
  }

  // Implements the manual sorting of items by columns.
  private class ListViewItemComparer : IComparer {
    private int col;
    private int inv = 1;

    public int Compare(object x, object y) {
      if (col == 3) // date
        return ((DateTime)((ListViewItem)y).SubItems[col].Tag).CompareTo(
            (DateTime)((ListViewItem)x).SubItems[col].Tag) * inv;
      if (col == 4) // size
        return ((decimal)((ListViewItem)y).SubItems[col].Tag).CompareTo(
            (decimal)((ListViewItem)x).SubItems[col].Tag) * inv;
      return string.Compare(((ListViewItem)x).SubItems[col].Text, ((ListViewItem)y).SubItems[col].Text) * inv;
    }

    public void Update(int column) {
      inv = col == column ? -inv : 1;
      col = column;
    }
  }

  private void ApplyDefaultColumnWidths() {
    var font = updateView.Font;
    var padding = TextRenderer.MeasureText("W", font).Width;
    int Fit(int column, string sample) =>
        Math.Max(TextRenderer.MeasureText(sample, font).Width, TextRenderer.MeasureText(updateView.Columns[column].Text, font).Width) + padding;

    updateView.Columns[1].Width = Fit(1, "Definition Updates");
    updateView.Columns[2].Width = Fit(2, "Application ID");
    updateView.Columns[3].Width = Fit(3, new DateTime(2088, 12, 28).ToString(CultureInfo.CurrentCulture.DateTimeFormat.ShortDatePattern));
    updateView.Columns[4].Width = Fit(4, "888.88 MB");
    updateView.Columns[5].Width = Fit(5, "Downloaded (!)");
    StretchTitleColumn();
  }

  private void StretchTitleColumn() {
    var otherColumnsWidth = 0;
    for (var i = 1; i < updateView.Columns.Count; i++)
      otherColumnsWidth += updateView.Columns[i].Width;
    var minWidth = TextRenderer.MeasureText("Title", updateView.Font).Width * 4;
    updateView.Columns[0].Width = Math.Max(minWidth, updateView.ClientSize.Width - otherColumnsWidth);
  }

  private void updateView_SizeChanged(object sender, EventArgs e) {
    StretchTitleColumn();
  }

  private void updateView_FontChanged(object sender, EventArgs e) {
    ApplyDefaultColumnWidths();
  }

  private void UpdateView_ColumnWidthChanged(object sender, ColumnWidthChangedEventArgs e) {
    if (e.ColumnIndex == 0)
      return;
    StretchTitleColumn();
  }

  private void selectUIFontToolStripMenuItem_Click(object sender, EventArgs e) {
    using (var fontDialog = new FontDialog()) {
      fontDialog.ShowColor = false;
      fontDialog.Font = Font;
      if (fontDialog.ShowDialog() != DialogResult.OK)
        return;
      if (Equals(fontDialog.Font, Font))
        return;
      Font = fontDialog.Font;
      SetConfig("UIFont", string.Format(CultureInfo.InvariantCulture, "{0};{1};{2}", Font.Name, Font.Size, (int)Font.Style));
    }
  }

  private void TryApplyUIFont() {
    try {
      var serialized = GetConfig("UIFont", null);
      if (string.IsNullOrWhiteSpace(serialized))
        return;
      var parts = serialized.Split(';');
      var name = parts[0];
      var size = float.Parse(parts[1], CultureInfo.InvariantCulture);
      var style = (FontStyle)int.Parse(parts[2]);
      Font = new Font(name, size, style);
    }
    catch (Exception ex) {
      AppLog.Line(Strings.Log_FontRestoreError, ex.Message);
    }
  }

  private void SavePosition() {
    var bounds = WindowState == FormWindowState.Normal
        ? Bounds
        : RestoreBounds;
    SetConfig("Window_X", bounds.X.ToString());
    SetConfig("Window_Y", bounds.Y.ToString());
    SetConfig("Window_Width", bounds.Width.ToString());
    SetConfig("Window_Height", bounds.Height.ToString());

    var state = WindowState == FormWindowState.Minimized
        ? FormWindowState.Normal
        : WindowState;
    SetConfig("Window_State", ((int)state).ToString());
  }

  private void RestorePosition() {
    var hasX = int.TryParse(GetConfig("Window_X"), out var x);
    var hasY = int.TryParse(GetConfig("Window_Y"), out var y);
    var hasW = int.TryParse(GetConfig("Window_Width"), out var w);
    var hasH = int.TryParse(GetConfig("Window_Height"), out var h);
    var hasAll = hasX && hasY && hasW && hasH;

    Rectangle bounds = new(x, y, w, h);
    var isVisible = Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(bounds));

    if (hasAll && isVisible) {
      StartPosition = FormStartPosition.Manual;
      Bounds = bounds;
      if (int.TryParse(GetConfig("Window_State"), out var stateValue)) {
        var state = (FormWindowState)stateValue;
        if (state != FormWindowState.Minimized) {
          WindowState = state;
        }
      }
    }
    else {
      StartPosition = FormStartPosition.CenterScreen;
    }
  }
}
