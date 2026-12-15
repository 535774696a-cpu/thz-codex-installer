using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

public static partial class Bootstrap {
    static InstallerWindow window;
    static readonly object jobLock = new object();
    static IntPtr job;
    static volatile bool cancelled;
    static bool installationComplete;

    [DllImport("kernel32.dll", SetLastError=true, CharSet=CharSet.Unicode)]
    static extern IntPtr CreateJobObject(IntPtr attributes, string name);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool AssignProcessToJobObject(IntPtr handle, IntPtr process);
    [DllImport("kernel32.dll")]
    static extern bool TerminateJobObject(IntPtr handle, uint exitCode);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);

    static void CheckCancelled() {
        if (cancelled) throw new OperationCanceledException();
    }
    static void StartChild(Process child) {
        lock (jobLock) {
            CheckCancelled();
            child.Start();
            if (installationComplete) return;
            if (!AssignProcessToJobObject(job,child.Handle)) {
                int error = Marshal.GetLastWin32Error();
                child.Kill();
                throw new System.ComponentModel.Win32Exception(error);
            }
        }
    }
    static void RequestCancel() {
        lock (jobLock) {
            if (cancelled || installationComplete) return;
            cancelled = true;
            if (job != IntPtr.Zero) TerminateJobObject(job,2);
        }
    }
    static void OnUI(Action action) {
        if (window != null && window.InvokeRequired) window.Invoke(action);
        else action();
    }
    sealed class Meter : Control {
        public int Percent, Frame;
        public Meter() { DoubleBuffered=true; }
        protected override void OnPaint(PaintEventArgs e) {
            e.Graphics.Clear(Color.FromArgb(48,57,67));
            int width=Width*Percent/100;
            e.Graphics.FillRectangle(Brushes.MediumSeaGreen,0,0,width,Height);
            if (Percent>0 && Percent<100) {
                e.Graphics.SetClip(new Rectangle(Math.Max(0,width-28),0,Math.Min(28,width),Height));
                for(int x=width-42+Frame%12;x<width+6;x+=12)
                    e.Graphics.DrawLine(Pens.PaleGreen,x,Height,x+6,0);
            }
        }
    }
    sealed class InstallerWindow : Form {
        readonly string[] names={"环境检查","下载组件","安装 Codex","基础配置","完成"};
        readonly string[] tags={"PREFLIGHT","DOWNLOAD","INSTALL","CONFIG","DONE"};
        readonly int[] thresholds={0,10,50,80,95};
        readonly Color accent=Color.FromArgb(106,225,161);
        readonly Label status,clock,heading,percent,footer;
        readonly Label[] steps=new Label[5];
        readonly Meter meter=new Meter();
        readonly RichTextBox history=new RichTextBox();
        readonly Button secondary,primary,shop;
        readonly CheckBox launch=new CheckBox();
        readonly Stopwatch elapsed=Stopwatch.StartNew();
        readonly System.Windows.Forms.Timer timer=new System.Windows.Forms.Timer();
        readonly AutoResetEvent answered=new AutoResetEvent(false);
        readonly Decoder decoder=Encoding.UTF8.GetDecoder();
        readonly StringBuilder line=new StringBuilder();
        readonly HashSet<string> observed=new HashSet<string>();
        long offset;
        int current;
        bool discard,canClose,choosing;
        string answer;

        Label Caption(string value,int x,int y,int w,int h,int size) {
            var label=new Label { Text=value, ForeColor=ForeColor, Font=new Font(Font.FontFamily,size), TextAlign=ContentAlignment.MiddleLeft };
            label.SetBounds(x,y,w,h); Controls.Add(label); return label;
        }
        Button ActionButton(string value,int x,int width) {
            var button=new Button {Text=value,FlatStyle=FlatStyle.Flat,BackColor=Color.FromArgb(39,48,56)};
            button.SetBounds(x,422,width,38); Controls.Add(button); return button;
        }
        public InstallerWindow() {
            Text="Codex 一键安装器"; ClientSize=new Size(732,480);
            FormBorderStyle=FormBorderStyle.FixedDialog; MaximizeBox=false;
            StartPosition=FormStartPosition.CenterScreen; BackColor=Color.FromArgb(23,28,34);
            ForeColor=Color.WhiteSmoke; Font=new Font("Microsoft YaHei UI",10);
            Caption(">_",24,12,55,56,23).ForeColor=accent;
            Caption(Text,85,12,380,35,18);
            status=Caption("Windows 版 · 安装中",86,49,320,25,10);
            clock=Caption("",542,25,165,30,11);
            heading=Caption("",24,88,608,32,14);
            percent=Caption("",641,88,72,32,14); percent.ForeColor=accent;
            meter.SetBounds(24,135,684,9); Controls.Add(meter);
            for(int i=0;i<5;i++) steps[i]=Caption("",24+i*138,153,135,52,10);
            history.SetBounds(24,216,684,150); history.ReadOnly=true; history.BorderStyle=BorderStyle.None;
            history.BackColor=Color.FromArgb(16,20,25); history.ForeColor=accent; history.DetectUrls=false;
            Controls.Add(history);
            footer=Caption("安装过程中请保持网络畅通，不要关闭窗口。",24,375,685,42,10);
            secondary=ActionButton("取消",450,116); primary=ActionButton("打开 Codex",578,130); primary.Enabled=false;
            shop=ActionButton("打开代充站",307,130); shop.Visible=false;
            shop.Click+=delegate { try { Process.Start(new ProcessStartInfo("https://wzyp.cn/shop/THZ"){UseShellExecute=true}); } catch { Notice("浏览器打开失败，请访问 https://wzyp.cn/shop/THZ"); } };
            launch.SetBounds(24,423,269,37); launch.Text="安装完成后打开 Codex"; launch.Checked=true; launch.Visible=false;
            Controls.Add(launch);
            launch.CheckedChanged+=delegate { primary.Text=launch.Checked?"打开 "+Bootstrap.ProductName:"完成"; };
            primary.Click+=delegate { if(choosing) Respond(primary.Text); };
            secondary.Click+=delegate { if(choosing) Respond(secondary.Text); else CancelInstall(); };
            FormClosing+=delegate(object sender,FormClosingEventArgs e) {
                if(canClose) return;
                e.Cancel=true;
                if(choosing && installationComplete) Respond("完成"); else CancelInstall();
            };
            MoveTo(0,"正在检查安装环境",0);
            timer.Interval=250; timer.Tick+=delegate { RefreshProgress(); }; timer.Start();
        }
        void CancelInstall() {
            RequestCancel();
            if(!cancelled) return;
            footer.Text="正在取消安装…"; secondary.Enabled=false;
            if(choosing) Respond("取消");
        }
        void Respond(string value) {
            answer=value; choosing=false; secondary.Enabled=false; primary.Enabled=false; answered.Set();
        }
        void MoveTo(int step,string detail,int progress) {
            if(step<current) return;
            if(step>current) Append(names[current]+"完成",true);
            current=step; meter.Percent=progress; percent.Text=progress+"%";
            heading.Text="第 "+(step+1)+" 步 · "+names[step]+" — "+detail;
            for(int i=0;i<5;i++) {
                steps[i].Text=(i<step || progress==100?"✓ ":"")+names[i]+"\n"+tags[i];
                steps[i].ForeColor=i<=step?accent:Color.Silver;
            }
            meter.Invalidate();
        }
        void EventLine(string record) {
            var match=Regex.Match(record,@"\bstage=([A-Z_]+) code=[A-Z_]+ .*?verification=(PENDING|NETWORK_NOTICE)(?:\s|$)");
            if(!match.Success) return;
            string key=match.Groups[1].Value, detail;
            int step;
            if(match.Groups[2].Value=="NETWORK_NOTICE") {key="NETWORK_NOTICE";detail="当前网络可能无法访问官方服务";step=current;}
            else switch(key) {
                case "LICENSE": case "PREFLIGHT": step=0;detail="检查安装环境";break;
                case "EXTRACT":step=0;detail="准备安装资源";break;
                case "PACKAGE_VERIFY":step=1;detail="核验下载组件";break;
                case "DOWNLOAD":step=1;detail="准备官方组件";break;
                case "INSTALL":step=2;detail="安装应用";break;
                case "CONFIG":step=3;detail="检查本地配置";break;
                case "DESKTOP_VERIFY": case "CODEX_VERIFY":step=3;detail="核验安装结果";break;
                case "FINAL_VERIFY":case "CLEANUP":step=4;detail="确认临时文件";break;
                default:return;
            }
            if(!observed.Add(key)) return;
            Append(detail,false); MoveTo(step,detail,thresholds[step]);
        }
        void Append(string message,bool success) {
            history.AppendText(DateTime.Now.ToString("HH:mm:ss")+"   "+message+(success?"  ✓":"")+"\n");
            history.ScrollToCaret();
        }
        void RefreshProgress() {
            clock.Text="已用时 "+((int)elapsed.Elapsed.TotalMinutes).ToString("00")+":"+elapsed.Elapsed.Seconds.ToString("00");
            meter.Frame+=3; meter.Invalidate();
            if(logPath==null) return;
            try {
                using(var stream=new FileStream(logPath,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete)) {
                    stream.Position=offset;
                    byte[] bytes=new byte[8192]; char[] chars=new char[8193];
                    int n=stream.Read(bytes,0,bytes.Length); offset+=n;
                    int count=decoder.GetChars(bytes,0,n,chars,0);
                    for(int i=0;i<count;i++) {
                        if(chars[i]=='\n') { if(!discard) EventLine(line.ToString()); line.Clear(); discard=false; }
                        else if(line.Length<8192) line.Append(chars[i]); else discard=true;
                    }
                }
            } catch(IOException) {} catch(UnauthorizedAccessException) {}
        }
        public string Ask(bool finish,string detail) {
            OnUI(delegate {
                CheckCancelled();
                RefreshProgress(); choosing=true;
                if(finish) {
                    installationComplete=true; elapsed.Stop(); timer.Stop();
                    MoveTo(4,"安装完成",100); Append("安装完成",true); status.Text="Windows 版 · 安装完成";
                    footer.Text="Codex 需 Plus 及以上会员才能使用；如遇网络配置、账号订阅问题，或需开通会员（付费），\n请联系客服 QQ：89523844，或点「打开代充站」自助开通。"; Append(detail,true);
                    Append("Codex 需 Plus 及以上会员才能使用，开通会员/网络/订阅问题联系客服 QQ：89523844",true);
                    shop.Visible=launch.Visible=true; launch.Text="安装完成后打开 "+Bootstrap.ProductName;
                    secondary.Visible=false; primary.Text="打开 "+Bootstrap.ProductName;
                } else {
                    MoveTo(4,"安装验证通过",95); Append("安装验证通过",true);
                    footer.Text="是否清理本次安装的临时文件？应用及用户配置会保留。";
                    secondary.Text="立即清理"; primary.Text="暂时保留";
                }
                primary.Enabled=secondary.Enabled=true;
            });
            answered.WaitOne(); CheckCancelled(); return answer;
        }
        public void ShowFailure(string code) {
            heading.Text=names[current]+"未完成 — "+code;
            steps[current].ForeColor=Color.LightSalmon;
            Append("安装未完成 · "+code,false);
        }
        public void End() {
            canClose=true; timer.Stop(); Close();
        }
        protected override void Dispose(bool disposing) {
            if(disposing) { timer.Dispose(); answered.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
