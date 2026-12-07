using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace GlassBoard;

/// <summary>
/// DWM 重启 / GPU 设备丢失后的自愈。
///
/// 背景：GPU 挂起时会触发 DWM 崩溃重启，WPF 进程的 D3D 渲染通道随之失效，
/// 表现为 COMException 0x88980406 (UCEERR_RENDERTHREADFAILURE)，窗口"存在但画不出来"。
/// 这种状态无法在进程内重建渲染通道，只能安全重启自身（配置已持久化）。
/// 带时间窗防抖，避免 GPU 持续故障时无限重启。
/// </summary>
public static class RenderRecovery
{
	/// <summary>UCEERR_RENDERTHREADFAILURE：渲染线程失败，DWM/设备丢失的典型错误。</summary>
	private const int UceErrRenderThreadFailure = unchecked((int)0x88980406);

	/// <summary>UCEERR_BAD_MEDIA（部分驱动重置后出现）。</summary>
	private const int UceErrBadMedia = unchecked((int)0x88980509);

	private const int DwmPollSeconds = 5;

	private const int WindowMinutes = 10;

	private const int MaxRestartsPerWindow = 2;

	private const int RestartDelayMs = 1500;

	/// <summary>DWM 启动时间明显变新（超过该秒数）视为重启，容忍时钟抖动。</summary>
	private const int DwmRestartToleranceSeconds = 2;

	private static readonly object gate = new object();

	private static DispatcherTimer watch;

	private static DateTime dwmStarted = DateTime.MinValue;

	private static bool recovering;

	private static string StatePath => Path.Combine(Store.Folder, "render-recovery.txt");

	public static bool IsRenderFailure(Exception ex)
	{
		for (Exception e = ex; e != null; e = e.InnerException)
		{
			if (e is COMException com)
			{
				if (com.HResult == UceErrRenderThreadFailure || com.HResult == UceErrBadMedia)
				{
					return true;
				}
			}
			string text = e.Message ?? string.Empty;
			if (text.IndexOf("UCEERR", StringComparison.OrdinalIgnoreCase) >= 0)
			{
				return true;
			}
		}
		return false;
	}

	public static void Start()
	{
		dwmStarted = DwmStartTime();
		watch = new DispatcherTimer(DispatcherPriority.Background)
		{
			Interval = TimeSpan.FromSeconds(DwmPollSeconds)
		};
		watch.Tick += delegate
		{
			try
			{
				CheckDwm();
			}
			catch (Exception ex)
			{
				Store.Log(ex);
			}
		};
		watch.Start();
		Store.Trace("RENDER WATCH start dwm=" + Format(dwmStarted));
	}

	private static string Format(DateTime value)
	{
		return (value == DateTime.MinValue) ? "unknown" : value.ToString("yyyy-MM-dd HH:mm:ss");
	}

	private static DateTime DwmStartTime()
	{
		DateTime result = DateTime.MinValue;
		try
		{
			Process[] processes = Process.GetProcessesByName("dwm");
			foreach (Process process in processes)
			{
				try
				{
					DateTime startTime = process.StartTime;
					if (startTime > result)
					{
						result = startTime;
					}
				}
				catch
				{
				}
				finally
				{
					process.Dispose();
				}
			}
		}
		catch
		{
		}
		return result;
	}

	/// <summary>DWM 重启后 WPF 渲染多半已失效，主动触发恢复（无需等用户操作）。</summary>
	private static void CheckDwm()
	{
		DateTime current = DwmStartTime();
		if (current == DateTime.MinValue)
		{
			return;
		}
		if (dwmStarted == DateTime.MinValue)
		{
			dwmStarted = current;
			return;
		}
		if (current <= dwmStarted.AddSeconds(DwmRestartToleranceSeconds))
		{
			return;
		}
		dwmStarted = current;
		Store.Trace("RENDER WATCH dwm restarted at " + Format(current));
		Recover("dwm-restart");
	}

	/// <summary>全局未处理异常入口：只接管渲染类异常，其它异常保持原有弹窗逻辑。</summary>
	public static void OnUnhandled(Exception ex)
	{
		if (!IsRenderFailure(ex))
		{
			return;
		}
		Store.Trace("RENDER FAILURE " + ex.GetType().Name + ": " + ex.Message);
		Recover("render-exception");
	}

	/// <summary>测试入口：不依赖真实 GPU 故障，验证"检测 → 重启 → 恢复"整条链路。</summary>
	public static void Simulate()
	{
		DispatcherTimer timer = new DispatcherTimer
		{
			Interval = TimeSpan.FromSeconds(2.0)
		};
		timer.Tick += delegate
		{
			timer.Stop();
			Store.Trace("RENDER SIMULATE start");
			Recover("simulate");
		};
		timer.Start();
	}

	public static void Recover(string reason)
	{
		lock (gate)
		{
			if (recovering)
			{
				return;
			}
			recovering = true;
		}
		try
		{
			if (!WithinBudget())
			{
				Store.Trace("RENDER RECOVERY skipped reason=" + reason + " budget exhausted");
				lock (gate)
				{
					recovering = false;
				}
				return;
			}
			NoteAttempt();
			Store.Trace("RENDER RECOVERY start reason=" + reason);
			DispatcherTimer delay = new DispatcherTimer
			{
				Interval = TimeSpan.FromMilliseconds(RestartDelayMs)
			};
			delay.Tick += delegate
			{
				delay.Stop();
				try
				{
					RestartSelf();
				}
				catch (Exception ex)
				{
					Store.Log(ex);
					Store.Trace("RENDER RECOVERY failed: " + ex.Message);
					lock (gate)
					{
						recovering = false;
					}
				}
			};
			delay.Start();
		}
		catch (Exception ex)
		{
			Store.Log(ex);
			lock (gate)
			{
				recovering = false;
			}
		}
	}

	/// <summary>窗口期内最多重启 MaxRestartsPerWindow 次，超出则只记日志，等用户手动处理。</summary>
	private static bool WithinBudget()
	{
		DateTime now = DateTime.Now;
		List<DateTime> attempts = ReadAttempts();
		int recent = 0;
		foreach (DateTime attempt in attempts)
		{
			if (now - attempt < TimeSpan.FromMinutes(WindowMinutes))
			{
				recent++;
			}
		}
		return recent < MaxRestartsPerWindow;
	}

	private static void NoteAttempt()
	{
		try
		{
			List<DateTime> attempts = ReadAttempts();
			attempts.Add(DateTime.Now);
			if (attempts.Count > 8)
			{
				attempts.RemoveRange(0, attempts.Count - 8);
			}
			List<string> lines = new List<string>();
			foreach (DateTime attempt in attempts)
			{
				lines.Add(attempt.ToString("yyyy-MM-dd HH:mm:ss"));
			}
			File.WriteAllLines(StatePath, lines);
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
	}

	private static List<DateTime> ReadAttempts()
	{
		List<DateTime> result = new List<DateTime>();
		try
		{
			if (!File.Exists(StatePath))
			{
				return result;
			}
			foreach (string line in File.ReadAllLines(StatePath))
			{
				if (DateTime.TryParse(line.Trim(), out var parsed))
				{
					result.Add(parsed);
				}
			}
		}
		catch (Exception ex)
		{
			Store.Log(ex);
		}
		return result;
	}

	private static void RestartSelf()
	{
		string exe = Process.GetCurrentProcess().MainModule.FileName;
		// 必须先释放单实例互斥体，否则新进程会被判定为"已有实例"而直接退出
		Program.ReleaseInstanceMutex();
		Process.Start(new ProcessStartInfo(exe)
		{
			UseShellExecute = true,
			WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
		});
		Store.Trace("RENDER RECOVERY restarted exe=" + exe);
		Application current = Application.Current;
		if (current != null)
		{
			current.Shutdown();
		}
	}
}
