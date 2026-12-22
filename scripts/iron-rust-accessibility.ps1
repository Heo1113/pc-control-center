# What a screen reader and UI automation see of the running IRON · Rust (a window of --demo). Run by the
# workflow in Windows PowerShell: through MSAA (oleacc) and through UI Automation.
param([Parameter(Mandatory)][string]$Exe)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type -ReferencedAssemblies Accessibility -TypeDefinition @'
using System; using System.Runtime.InteropServices; using System.Text; using Accessibility;
public static class Acc {
  [DllImport("user32", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string c, string t);
  [DllImport("user32", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  [DllImport("oleacc")] static extern int AccessibleObjectFromWindow(IntPtr h, uint id, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IAccessible o);
  static IAccessible Client(IntPtr h) {
  var iid = new Guid("618736e0-3c3d-11cf-810c-00aa00389b71"); IAccessible o;
  var hr = AccessibleObjectFromWindow(h, 0xFFFFFFFC, ref iid, out o);
  if (hr != 0) throw new Exception("AccessibleObjectFromWindow 0x" + hr.ToString("x8"));
  return o;
  }
  public static string[] List(IntPtr hwnd) {
  var o = Client(hwnd);
  var r = new string[o.accChildCount];
  for (var i = 0; i < r.Length; i++) { int x, y, w, h; o.accLocation(out x, out y, out w, out h, i + 1); r[i] = o.get_accRole(i + 1) + "|" + o.get_accName(i + 1) + "|" + x + "," + y + " " + w + "x" + h; }
  return r;
  }
  public static void Press(IntPtr hwnd, int child) { Client(hwnd).accDoDefaultAction(child); }
}
// the native client (what Narrator uses); only the methods called here have their signatures, the others hold their places
[ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IUia {
  void _1(); void _2(); void _3();
  IUiaElement ElementFromHandle(IntPtr h);
  void _4(); void _5(); void _6(); void _7(); void _8(); void _9(); void _10(); void _11(); void _12(); void _13(); void _14(); void _15(); void _16(); void _17();
  [return: MarshalAs(UnmanagedType.IUnknown)] object CreateTrueCondition();
}
[ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IUiaElement {
  void _1(); void _2(); void _3();
  IUiaElements FindAll(int scope, [MarshalAs(UnmanagedType.IUnknown)] object condition);
  void _4(); void _5(); void _6(); void _7(); void _8(); void _9(); void _10(); void _11(); void _12(); void _13(); void _14(); void _15(); void _16(); void _17();
  int CurrentControlType();
  void _18();
  [return: MarshalAs(UnmanagedType.BStr)] string CurrentName();
}
[ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IUiaElements {
  int Length();
  IUiaElement Get(int index);
}
public static class Uia {
  public static string[] List(IntPtr h) {
    var uia = (IUia)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("ff48dba4-60ef-4201-aa87-54103eef594e")));
    var all = uia.ElementFromHandle(h).FindAll(4, uia.CreateTrueCondition());
    var r = new string[all.Length()];
    for (var i = 0; i < r.Length; i++) { var e = all.Get(i); r[i] = e.CurrentControlType() + "|" + e.CurrentName(); }
    return r;
  }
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
  $items = [Acc]::List($main)
  "MSAA: $($items.Count) items"
  $items | ForEach-Object { "  $_" }
  foreach ($n in '설정', '트레이로 숨기기', '프로세스 상세 열기 또는 접기', 'GPU 필터 전체', '01  계측') { Want "has $n" (@($items | Where-Object { $_ -like "43|$n|*" }).Count) 1 }
  Want 'has a process' (@($items | Where-Object { $_ -match '^34\|.+ · PID \d+ · ' }).Count -ge 1) $true
  $all = [Uia]::List($main)
  "UI Automation: $($all.Count) elements"
  $all | Select-Object -First 60 | ForEach-Object { "  $_" }
  foreach ($n in '설정', '01  계측', 'GPU 필터 전체') { Want "UI Automation has $n" (@($all | Where-Object { $_ -like "*|$n" }).Count) 1 }
  $at = 0..($items.Count - 1) | Where-Object { $items[$_] -like '43|설정|*' } | Select-Object -First 1
  if ($null -ne $at) {
  [Acc]::Press($main, $at + 1); Start-Sleep 1
  Want 'caption after pressing 설정' (Caption) 'IRON   /   설정    ·    모의 데이터'
  }
  $p.Refresh(); "private: $before MB before, $([Math]::Round($p.PrivateMemorySize64 / 1MB, 1)) MB after"
  if ($p.HasExited) { $bad.Add('the window closed') }
} finally { if (-not $p.HasExited) { $p.Kill() } }
if ($bad.Count) { Write-Host "accessibility check: $($bad -join '; ')"; exit 1 }
