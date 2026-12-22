# What a screen reader and UI automation see of the running IRON · Rust (a window of --demo). Run by the
# workflow in Windows PowerShell: through MSAA (oleacc), and through the managed UI Automation client.
param([Parameter(Mandatory)][string]$Exe)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type -ReferencedAssemblies Accessibility -TypeDefinition @'
using System; using System.Runtime.InteropServices; using System.Text; using Accessibility;
public static class Acc {
  [DllImport("user32", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string c, string t);
  [DllImport("user32", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  [DllImport("oleacc")] static extern int AccessibleObjectFromWindow(IntPtr h, uint id, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IAccessible o);
  public static IAccessible Client(IntPtr h) {
  var iid = new Guid("618736e0-3c3d-11cf-810c-00aa00389b71"); IAccessible o;
  var hr = AccessibleObjectFromWindow(h, 0xFFFFFFFC, ref iid, out o);
  if (hr != 0) throw new Exception("AccessibleObjectFromWindow 0x" + hr.ToString("x8"));
  return o;
  }
  public static string[] List(IAccessible o) {
  var r = new string[o.accChildCount];
  for (var i = 0; i < r.Length; i++) { int x, y, w, h; o.accLocation(out x, out y, out w, out h, i + 1); r[i] = o.get_accRole(i + 1) + "|" + o.get_accName(i + 1) + "|" + x + "," + y + " " + w + "x" + h; }
  return r;
  }
  public static void Press(IAccessible o, int child) { o.accDoDefaultAction(child); }
}
'@
$p = Start-Process $Exe -ArgumentList '--demo', '--tab', 'overview', '--layout', 'viewer', '--settings-dir', "$env:TEMP/iron-uia", '--exit-after', '60' -PassThru
$bad = New-Object System.Collections.Generic.List[string]
function Want($what, $is, $should) { "{0}: {1} (want {2})" -f $what, $is, $should; if ($is -ne $should) { $bad.Add($what) } }
try {
  Start-Sleep 4
  $main = [Acc]::FindWindow('IronRust.Main', [NullString]::Value)
  if ($main -eq [IntPtr]::Zero) { throw 'no window' }
  function Caption { $s = New-Object System.Text.StringBuilder 200; [void][Acc]::GetWindowText($main, $s, 200); $s.ToString() }
  $p.Refresh(); $before = [Math]::Round($p.PrivateMemorySize64 / 1MB, 1)
  Want 'caption' (Caption) 'IRON   /   하드웨어 모니터    ·    모의 데이터'
  $client = [Acc]::Client($main)
  $items = [Acc]::List($client)
  "MSAA: $($items.Count) items"
  $items | ForEach-Object { "  $_" }
  foreach ($n in '설정', '트레이로 숨기기', '프로세스 상세 열기 또는 접기', 'GPU 필터 전체', '01  계측') { Want "has $n" (@($items | Where-Object { $_ -like "43|$n|*" }).Count) 1 }
  Want 'has a process' (@($items | Where-Object { $_ -match '^34\|.+ · PID \d+ · ' }).Count -ge 1) $true
  Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
  $root = [System.Windows.Automation.AutomationElement]::FromHandle($main)
  $all = @($root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition))
  "UI Automation: $($all.Count) elements"
  $all | Select-Object -First 12 | ForEach-Object { "  $($_.Current.ControlType.ProgrammaticName) | $($_.Current.Name)" }
  Want 'UI Automation sees them' ($all.Count -ge $items.Count) $true
  $at = 0..($items.Count - 1) | Where-Object { $items[$_] -like '43|설정|*' } | Select-Object -First 1
  if ($null -ne $at) {
  [Acc]::Press($client, $at + 1); Start-Sleep 1
  Want 'caption after pressing 설정' (Caption) 'IRON   /   설정    ·    모의 데이터'
  }
  $p.Refresh(); "private: $before MB before, $([Math]::Round($p.PrivateMemorySize64 / 1MB, 1)) MB after"
  if ($p.HasExited) { $bad.Add('the window closed') }
} finally { if (-not $p.HasExited) { $p.Kill() } }
if ($bad.Count) { Write-Host "accessibility check: $($bad -join '; ')"; exit 1 }
