// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.ComponentModel;

namespace RdpSync.Linux.Services;

public sealed class LanguageService : INotifyPropertyChanged
{
    private string _code = "zh-CN";

    public event PropertyChangedEventHandler? PropertyChanged;

    public string CurrentCode => _code;

    public void SetLanguage(string? code)
    {
        var normalized = code switch
        {
            "zh-TW" => "zh-TW",
            "en-US" => "en-US",
            _ => "zh-CN",
        };
        if (string.Equals(_code, normalized, StringComparison.Ordinal))
            return;
        _code = normalized;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    private string Pick(string zhCn, string zhTw, string enUs) => _code switch
    {
        "zh-TW" => zhTw,
        "en-US" => enUs,
        _ => zhCn,
    };

    public string SearchWatermark => Pick(
        "搜索名称、主机、用户名或标签…",
        "搜尋名稱、主機、使用者名稱或標籤…",
        "Search name, host, user, or tags…");

    public string SortButton => Pick("⇅ 排序", "⇅ 排序", "⇅ Reorder");
    public string FinishSortButton => Pick("✓ 完成排序", "✓ 完成排序", "✓ Done");
    public string ReorderHint => Pick(
        "排序模式已开启：可置顶、前移或后移卡片，自定义顺序将随 WebDAV 同步",
        "排序模式已開啟：可置頂、前移或後移卡片，自訂順序將隨 WebDAV 同步",
        "Reorder mode active: pin, move earlier or later; custom order syncs via WebDAV");

    public string WebDavButton => "☁ WebDAV ▾";
    public string NewDeviceButton => Pick("+ 新建", "+ 新增", "+ New");
    public string SettingsTooltip => Pick("设置", "設定", "Settings");
    public string BackToDevices => Pick("← 返回设备列表", "← 返回裝置清單", "← Back to Devices");
    public string SettingsTitle => Pick("设置", "設定", "Settings");
    public string PhoneTabTitle => Pick("远程手机", "遠端手機", "Phone");
    public string WirelessPairButton => Pick("无线配对", "無線配對", "Wireless Pair");
    public string ScanUsbButton => Pick("扫描 USB", "掃描 USB", "Scan USB");

    public string EditLabel => Pick("编辑", "編輯", "Edit");
    public string DeleteLabel => Pick("删除", "刪除", "Delete");
    public string ConnectLabel => Pick("连接", "連線", "Connect");
    public string PinTopLabel => Pick("⇈ 置顶", "⇈ 置頂", "⇈ Top");
    public string MovePrevLabel => Pick("← 前移", "← 前移", "← Prev");
    public string MoveNextLabel => Pick("后移 →", "後移 →", "Next →");

    public string FormatDeviceCount(int count) => _code switch
    {
        "zh-TW" => $"{count} 台裝置",
        "en-US" => count == 1 ? "1 Device" : $"{count} Devices",
        _ => $"{count} 台设备",
    };

    public string WebDavPullLabel => Pick("从云端拉取 (覆盖本机)", "從雲端拉取 (覆蓋本機)", "Pull from Cloud");
    public string WebDavMergeLabel => Pick("双向合并同步 (推荐)", "雙向合併同步 (推薦)", "Two-Way Merge");
    public string WebDavPushLabel => Pick("上传到云端 (覆盖云端)", "上傳到雲端 (覆蓋雲端)", "Upload to Cloud");
    public string WebDavConfigLabel => Pick("配置 WebDAV 账号…", "設定 WebDAV 帳號…", "Configure WebDAV…");

    public string AppearanceSectionTitle => Pick("外观与语言", "外觀與語言", "Appearance & Language");
    public string SystemSectionTitle => Pick("系统启动与托盘", "系統啟動與系統列", "Startup & System Tray");
    public string SessionSectionTitle => Pick("会话体验偏好", "連線工作階段偏好", "Session Preferences");
    public string StorageSectionTitle => Pick("本地加密存储与诊断日志", "本機加密儲存與診斷日誌", "Encrypted Storage & Diagnostics");
}
