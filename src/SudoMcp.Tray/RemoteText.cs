namespace SudoMcp.Tray;

public static class RemoteText
{
    static string T(string zh, string en) => L.T(zh, en);
    public static string Host => T("执行端", "Host");
    public static string Local => T("本机 Windows", "Local Windows");
    public static string Actor => T("提交者", "Submitted by");
    public static string Target => T("执行身份", "Run as");
    public static string Once => T("仅此一次", "Once");
    public static string OnceNote => T("只允许这一次执行。", "Allow this execution only.");
    public static string Scope => T("限时授权只适用于同一主机和 UID，且执行身份、参数、工作目录和超时必须完全相同。",
        "Timed access requires the same host, UID, identity, arguments, directory and timeout.");
    public static string Root => T("命令将以 root 身份运行，可更改整台主机。请核对完整参数。", "Runs as root with full control of the host. Review every argument.");
    public static string Offline => T("远端离线", "Remote offline");
    public static string NoDevice => T("找不到有效的配对证书", "Pairing certificate unavailable");
    public static string Timeout => T("命令超时", "Command timed out");
    public static string Expired => T("请求或有效期已过期", "Request or duration expired");
    public static string Truncated => T("源端已截断输出", "Output truncated on host");
    public static string Cancelling => T("正在等待进程退出", "Waiting for process to exit");
    public static string Pass => T("通行模式", "Auto-approve");
    public static string PassHint => T("自动批准本机和所有已配对主机的待处理及新请求，退出托盘后关闭。", "Approve pending and new requests on this PC and all paired hosts until the tray exits.");
    public static string Allowed => T("已自动批准", "Approved automatically");
    public static string TryPass => T("试听通行提示", "Preview automatic approval");
    public static string TryRequest => T("试听标准请求", "Preview request");
    public static string Check => T("操作结果待同步", "Check status after sync");
    public static string ConfigError => T("配对配置有误", "Pairing error");
}
