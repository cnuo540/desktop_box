using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace DesktopBox.Services;

/// <summary>剪贴板读写的重试封装。
///
/// 微信 / QQ 这类程序会长时间"钉住"剪贴板(它们轮询新内容时会一直持有 OpenClipboard),
/// 这段时间里 <see cref="Clipboard.SetDataObject"/> / <see cref="Clipboard.ContainsData"/>
/// 会抛 <c>CLIPBRD_E_CANT_OPEN (0x800401D0)</c>。
///
/// 实测真机日志:
///   WARN [Item.Copy] OpenClipboard 失败 (0x800401D0 (CLIPBRD_E_CANT_OPEN))
///   INFO [MainWindow.Copy] Ctrl+C 在界面上:复制 0 个文件(桌面选中 1 个)
/// 明明选中了文件却复制 0 个 = 一次失败就放弃 → 剪贴板里还是旧内容 →
/// 到微信里粘贴什么也拿不到;而某次正好碰上剪贴板空档就成功了,
/// 于是表现为"前几次都没反应,试几次之后才行"。
///
/// 所以这里短间隔重试,并且:
///   • 用 <c>copy: false</c> 而不是 <c>true</c> —— true 会走 OleFlushClipboard,持锁时间明显更长,
///     跟微信抢剪贴板时几乎必输;false 只做 OleSetClipboard,窗口小得多,数据由本进程持有
///     (我们一直常驻,所以不存在"程序关了剪贴板就没内容"的问题)。
///   • 重试窗口放到 ~2 秒(20 次递增退避)—— 微信在前台时会持续轮询剪贴板,
///     8 次共 300ms 实测不够(真机日志:剪贴板被占用,重试 8 次仍失败)。
///   另外偶尔会抛 NotImplementedException(WPF 剪贴板在特定 COM 状态下的怪毛病),一并重试。
/// </summary>
internal static class ClipboardHelper
{
    private const uint ClipbrdCannotOpen = 0x800401D0;
    private const int DefaultAttempts = 20;

    /// <summary>写剪贴板。成功返回 true。</summary>
    public static bool TrySet(DataObject data, int attempts = DefaultAttempts)
    {
        for (var i = 0; i < attempts; i++)
        {
            try
            {
                // copy:false:不做 OleFlushClipboard,抢占窗口小、成功率高(见类型注释)
                Clipboard.SetDataObject(data, copy: false);
                if (i > 0) LogService.Info("Clipboard.Set", $"第 {i + 1} 次重试成功");
                return true;
            }
            catch (COMException ex) when ((uint)ex.HResult == ClipbrdCannotOpen)
            {
                Thread.Sleep(Math.Min(200, 20 + i * 20));
            }
            catch (NotImplementedException)
            {
                Thread.Sleep(Math.Min(200, 20 + i * 20));
            }
            catch (Exception ex)
            {
                LogService.Warn("Clipboard.Set", $"写入失败: {ex.GetType().Name} {LogService.Truncate(ex.Message, 120)}");
                return false;
            }
        }

        LogService.Warn("Clipboard.Set", $"剪贴板被占用,重试 {attempts} 次仍失败(微信等程序正在轮询)");
        return false;
    }

    /// <summary>读剪贴板里某个格式的数据;被占用时重试,读不到返回 null。</summary>
    public static object? TryGet(string format, int attempts = DefaultAttempts)
    {
        for (var i = 0; i < attempts; i++)
        {
            try
            {
                if (!Clipboard.ContainsData(format)) return null;
                return Clipboard.GetData(format);
            }
            catch (COMException ex) when ((uint)ex.HResult == ClipbrdCannotOpen)
            {
                Thread.Sleep(Math.Min(200, 20 + i * 20));
            }
            catch (NotImplementedException)
            {
                Thread.Sleep(Math.Min(200, 20 + i * 20));
            }
            catch (Exception ex)
            {
                LogService.Warn("Clipboard.Get", $"{format}: {ex.GetType().Name} {LogService.Truncate(ex.Message, 120)}");
                return null;
            }
        }

        LogService.Warn("Clipboard.Get", $"{format}: 剪贴板被占用,重试 {attempts} 次仍失败");
        return null;
    }
}
