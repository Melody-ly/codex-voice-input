using System;
using System.IO;
using System.Text;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using System.Runtime.InteropServices;
using System.Threading;
using Timer = System.Windows.Forms.Timer;

static class Desktop {
    [StructLayout(LayoutKind.Sequential)] public struct Rect {
        public int Left,Top,Right,Bottom;
        public int Width { get {return Right-Left;} }
        public int Height {get {return Bottom-Top;}}
    }
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out Rect rect);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern IntPtr FindWindow(string cls,string title);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h,int id,uint modifiers,uint key);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h,out uint id);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access,bool inherit,uint id);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] static extern int GetPackageFamilyName(IntPtr proc,ref uint n,StringBuilder s);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h,uint fl,StringBuilder path,ref uint n);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern uint SendInput(uint count, KeyInput[] input, int size);
    // Windows 11 x64 INPUT with the KEYBDINPUT variant.
    [StructLayout(LayoutKind.Explicit,Size=40)] struct KeyInput {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public ushort vk;
        [FieldOffset(10)] public ushort code;
        [FieldOffset(12)] public uint flags;
    }
    public static bool IsClient(uint id) {
        IntPtr h=OpenProcess(0x1000,false,id);
        if(h==IntPtr.Zero) return false;
        try {
            uint n=1024;
            var path=new StringBuilder(1024);
            if(!QueryFullProcessImageName(h,0,path,ref n)) return false;
            var fn=Path.GetFileName(path.ToString()).ToLowerInvariant();
            if(fn!="chatgpt.exe" && fn!="codex.exe") return false;
            n=256;
            var pkg=new StringBuilder(256);
            return GetPackageFamilyName(h,ref n,pkg)==0 &&
                String.Equals(pkg.ToString(),"OpenAI.Codex_2p2nqsd0c76g0",StringComparison.OrdinalIgnoreCase);
        } finally {CloseHandle(h);}
    }
    public static bool Match(IntPtr h) {
        if(h==IntPtr.Zero || IsIconic(h))return false;
        uint pid;
        return GetWindowThreadProcessId(h,out pid)!=0 && IsClient(pid);
    }
    public static string Clean(string text) {
        StringBuilder s=new StringBuilder();
        foreach(char c in text) {
            if(c=='\n'||c=='\t') s.Append(' ');
            else if(!Char.IsControl(c))s.Append(c);
        }
        return s.ToString().Trim();
    }
    public static bool KeysUp() {
        foreach(int v in new int[]{0x11,0x12,0x10,0x5B,0x5C,0x4D,0x1B,0x0D,0x08,0x2E})
            if((GetAsyncKeyState(v)&0x8000)!=0)return false;
        return true;
    }
    public static bool Apply(IntPtr target,LiveDraft.Action action) {
        bool submit=action.Kind==LiveDraft.Step.Send;
        if(!submit && action.Kind!=LiveDraft.Step.Write)return false;
        string text=action.Insert;
        int remove=action.Erase;
        if(text.Length>6000 || remove>6000 || !KeysUp())return false;
        var strokes=new KeyInput[2*(submit?1:remove+text.Length)];
        for(int i=0;i<(submit?1:remove);i++){
            ushort code=submit?(ushort)13:(ushort)8;
            strokes[2*i]=new KeyInput{type=1,vk=code};
            strokes[2*i+1]=new KeyInput{type=1,vk=code,flags=2};
        }
        for(int i=0;!submit && i<text.Length;i++) {
            strokes[2*(i+remove)]=new KeyInput{type=1,code=text[i],flags=4};
            strokes[2*(i+remove)+1]=new KeyInput{type=1,code=text[i],flags=6};
        }
        if(!Match(target)||GetForegroundWindow()!=target) return false;
        return SendInput((uint)strokes.Length,strokes,40)==strokes.Length;
    }
}

sealed class MicBar : Form {
    enum Stage { Idle, Loading, Listening, Finishing, Inserting, Cancelling, Notice }
    Stage mode=Stage.Idle;
    IntPtr client=IntPtr.Zero;
    bool shortcut=false,esc=false,over=false,press=false,drag=false,loaded=false,disposedApp=false;
    Point first,origin;
    int edge=20,bottom=105;
    DateTime deadline=DateTime.MinValue, lastActive=DateTime.UtcNow, started, nextWarmup=DateTime.MinValue;
    string draft="",counter="",notice="";
    LiveDraft live;
    bool pendingRead,sendAfterPause,askedMic;
    long nextRead,firstProbe;
    int generation;
    readonly Stopwatch clock=Stopwatch.StartNew();
    float scale=1;
    Timer timer=new Timer();
    ToolTip tip=new ToolTip();
    ContextMenuStrip menu=new ContextMenuStrip();
    Process worker;
    readonly string home=AppDomain.CurrentDomain.BaseDirectory;
    readonly string prefPath;
    const string LinkName="Codex Voice Input.lnk";
    string autostart {get{return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup),LinkName);}}
    string launcher {get{return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs),LinkName);}}
    bool autoSend=Array.Exists(Environment.GetCommandLineArgs(),s=>s=="--auto-send");
    static string Python {get{return Path.Combine(AppDomain.CurrentDomain.BaseDirectory,@".venv\Scripts\python.exe");}}
    const string prefix="Codex 中文听写";
    protected override bool ShowWithoutActivation {get{return true;}}
    protected override CreateParams CreateParams {
        get {var p=base.CreateParams;p.ExStyle|=0x08000000|0x80;return p;}
    }
    protected override void WndProc(ref Message m) {
        if(m.Msg==0x21){m.Result=(IntPtr)3;return;}
        if(m.Msg==0x0312){
            if(m.WParam.ToInt32()==811)Toggle();
            if(m.WParam.ToInt32()==812)Abort();
            return;
        }
        base.WndProc(ref m);
    }
    public MicBar(string testPosition=null) {
        prefPath=testPosition??Path.Combine(home,"position.txt");
        Text=prefix;AutoScaleMode=AutoScaleMode.None;
        ShowInTaskbar=false;TopMost=true;FormBorderStyle=FormBorderStyle.None;
        BackColor=Color.FromArgb(26,30,40);
        DoubleBuffered=true;Cursor=Cursors.Hand;
        try {
            var arr=File.ReadAllLines(prefPath);
            int x,y;
            if(arr.Length==2 && int.TryParse(arr[0],out x)&& int.TryParse(arr[1],out y)){
                edge=Math.Max(0,Math.Min(32000,x));bottom=Math.Max(0,Math.Min(32000,y));
            }
        } catch {}
        tip.InitialDelay=420;tip.ReshowDelay=120;tip.ShowAlways=true;
        menu.Items.Add("重置位置",null,delegate {edge=20;bottom=105;SavePosition();});
        var startOption=new ToolStripMenuItem("登录 Windows 后启动");
        startOption.Checked=File.Exists(autostart);
        startOption.Click+=delegate{
            try{
                if(File.Exists(autostart)){
                    if(File.Exists(launcher) && Convert.ToBase64String(File.ReadAllBytes(launcher))==Convert.ToBase64String(File.ReadAllBytes(autostart))) File.Delete(autostart);
                    else Info("请在启动应用中管理");
                } else File.Copy(launcher,autostart,false);
            }catch{Info("未能修改启动选项");}
            startOption.Checked=File.Exists(autostart);
        };
        startOption.Enabled=File.Exists(launcher);
        menu.Items.Add(startOption);
        var sendOption=new ToolStripMenuItem("停顿 2 秒后发送整条草稿"){Checked=autoSend,CheckOnClick=true};
        sendOption.CheckedChanged+=delegate{autoSend=sendOption.Checked;UpdateTip();};
        menu.Items.Add(sendOption);
        menu.Items.Add("退出听写",null,delegate {Close();Application.ExitThread();});
        ContextMenuStrip=menu;
        menu.Opening+=delegate(object sender,System.ComponentModel.CancelEventArgs e) {
            if(mode!=Stage.Idle&&mode!=Stage.Notice){e.Cancel=true;Abort();}
        };
        var h=Handle;
        timer.Interval=100;timer.Tick+=delegate{TickUI();};
        timer.Start();
        Application.ApplicationExit+=delegate{Shutdown();};
        FormClosing+=delegate{Shutdown();};
    }
    void SavePosition() {
        string temp=prefPath+".new";
        try{
            File.WriteAllLines(temp,new string[]{edge.ToString(),bottom.ToString()});
            if(File.Exists(prefPath))File.Replace(temp,prefPath,null);
            else File.Move(temp,prefPath);
        }catch{Refuse("位置未能保存");}
    }
    Rectangle Frame(IntPtr w,Desktop.Rect r){
        Rectangle area=Screen.FromHandle(w).WorkingArea;
        return Rectangle.Intersect(area,Rectangle.FromLTRB(r.Left,r.Top,r.Right,r.Bottom));
    }
    Point ClampPosition(Rectangle frame,Point requested,Size size){
        int margin=Math.Min(P(5),Math.Max(0,Math.Min(frame.Width-size.Width,frame.Height-size.Height)/2));
        return new Point(Math.Max(frame.Left+margin,Math.Min(frame.Right-size.Width-margin,requested.X)),
                         Math.Max(frame.Top+margin,Math.Min(frame.Bottom-size.Height-margin,requested.Y)));
    }
    Point SavedLocation(Rectangle frame,Size size){
        return ClampPosition(frame,new Point(frame.Right-P(edge)-size.Width,frame.Bottom-P(bottom)-size.Height),size);
    }
    void StoreDrop(Rectangle frame,Point requested,Size size){
        Point drop=ClampPosition(frame,requested,size);
        edge=(int)Math.Round((frame.Right-drop.X-size.Width)/scale);
        bottom=(int)Math.Round((frame.Bottom-drop.Y-size.Height)/scale);
        SavePosition();
    }
    void CancelDrag(){
        drag=press=false;
        if(Capture)Capture=false;
    }
    void Info(string s) {
        ReleaseEditor();notice=s;mode=Stage.Notice;
        deadline=DateTime.UtcNow.AddSeconds(3.2);UpdateKeys();Invalidate();
    }
    void UpdateKeys() {
        bool wantEsc=client!=IntPtr.Zero && mode!=Stage.Idle && mode!=Stage.Notice;
        if(wantEsc && !esc)esc=Desktop.RegisterHotKey(Handle,812,0x4000,27);
        if(!wantEsc && esc){Desktop.UnregisterHotKey(Handle,812);esc=false;}
    }
    void Unbind(){
        if(shortcut){Desktop.UnregisterHotKey(Handle,811);shortcut=false;}
        if(esc){Desktop.UnregisterHotKey(Handle,812);esc=false;}
    }
    void Shutdown(){
        if(disposedApp)return;disposedApp=true;
        timer.Stop();Unbind();ReleaseEditor();StopWorker();
    }
    void StopWorker(){
        var old=worker;worker=null; loaded=false;
        if(old==null)return;
        try{if(!old.HasExited){WriteCommand(old,"quit");old.StandardInput.Close();}}catch{}
        ThreadPool.QueueUserWorkItem(delegate{
            try{if(!old.WaitForExit(2000))old.Kill();}catch{}finally{old.Dispose();}
        });
    }
    void Post(Action action) {
        try {if(!disposedApp && IsHandleCreated)BeginInvoke(action);}catch(InvalidOperationException){}
    }
    static ProcessStartInfo WorkerArgs(string dir,string more) {
        ProcessStartInfo a=new ProcessStartInfo(Python,"-I -B -u -X utf8 \""+Path.Combine(dir,"voice_local.py")+"\""+more);
        a.WorkingDirectory=dir;a.UseShellExecute=false;a.CreateNoWindow=true;
        a.RedirectStandardInput=true;a.RedirectStandardOutput=true;a.RedirectStandardError=true;
        a.StandardOutputEncoding=Encoding.UTF8;a.StandardErrorEncoding=Encoding.UTF8;
        return a;
    }
    void LoadWorker() {
        if(worker!=null)return;
        var p=new Process{StartInfo=WorkerArgs(home,""),EnableRaisingEvents=true};
        p.OutputDataReceived+=delegate(object sender,DataReceivedEventArgs e){
            string line=e.Data;
            if(!String.IsNullOrEmpty(line))Post(delegate{if(p==worker)OnLine(line);});
        };
        p.ErrorDataReceived+=delegate{};
        p.Exited+=delegate{Post(delegate{
            if(worker!=p)return;
            worker=null;loaded=false;p.Dispose();
            if(mode!=Stage.Idle && mode!=Stage.Notice)Info("听写服务未启动");
        });};
        try {
            worker=p;p.Start();p.BeginOutputReadLine();p.BeginErrorReadLine();
        } catch {worker=null;p.Dispose();Info("未找到语音组件");}
    }
    static void WriteCommand(Process p,string command){
        var bytes=Encoding.ASCII.GetBytes(command+"\n");
        var stream=p.StandardInput.BaseStream;
        stream.Write(bytes,0,bytes.Length);stream.Flush();
    }
    bool Tell(string s) {
        try { if(worker!=null && !worker.HasExited){WriteCommand(worker,s);return true;} }catch{}
        StopWorker();return false;
    }
    void Abort(){
        if(mode==Stage.Idle || mode==Stage.Notice || mode==Stage.Cancelling)return;
        ReleaseEditor();
        if(mode==Stage.Finishing){StopWorker();mode=Stage.Idle;}
        else if(mode==Stage.Inserting || !loaded || !Tell("cancel"))mode=Stage.Idle;
        else{mode=Stage.Cancelling; deadline=DateTime.UtcNow.AddSeconds(2);}
        UpdateKeys();Invalidate();
    }
    void Toggle(){
        if(!ActiveClient()||menu.Visible)return;
        if(mode==Stage.Listening){
            mode=Stage.Finishing;deadline=DateTime.UtcNow.AddSeconds(8);
            if(!Tell("stop"))Info("听写已停止");
        }else if(mode==Stage.Loading||mode==Stage.Inserting){Abort();}
        else if(mode==Stage.Idle||mode==Stage.Notice){
            ReleaseEditor();live=new LiveDraft();firstProbe=clock.ElapsedMilliseconds;
            mode=Stage.Loading;lastActive=DateTime.UtcNow;
            deadline=DateTime.UtcNow.AddSeconds(36);
            if(worker==null)LoadWorker();
            ProbeEditor();
        }
        UpdateKeys();Invalidate();
    }
    bool ActiveClient(){return Desktop.GetForegroundWindow()==client && Desktop.Match(client);}
    void ReleaseEditor(){
        generation++;pendingRead=askedMic=sendAfterPause=false;
        nextRead=0;draft=counter="";
        if(live!=null)live.Cancel();
        live=null;
    }
    void StartIfReady(){
        if(mode!=Stage.Loading || askedMic || !loaded || live==null || !live.Ready)return;
        if(!ActiveClient()){Abort();return;}
        askedMic=true;
        if(!Tell("start"))Info("请重试听写");
    }
    void Refuse(string why){
        bool recording=askedMic && (mode==Stage.Loading||mode==Stage.Listening||mode==Stage.Finishing);
        if(recording)StopWorker();
        Info(why);
    }
    void ProbeEditor(){
        if(pendingRead||live==null||clock.ElapsedMilliseconds<nextRead)return;
        if(mode!=Stage.Loading && mode!=Stage.Listening && mode!=Stage.Inserting)return;
        int epoch=generation;IntPtr w=client;
        pendingRead=true;
        long at=clock.ElapsedMilliseconds;
        ThreadPool.QueueUserWorkItem(delegate{
            EditorView view=Composer.Read(w);
            Post(delegate{
                if(epoch!=generation || live==null)return;
                pendingRead=false;
                if(!ActiveClient()){Abort();return;}
                long now=clock.ElapsedMilliseconds;
                nextRead=now+65;
                if(!live.Ready){
                    if(!live.Begin(view)){
                        if(now-firstProbe>1800|| (view!=null && view.Selected))
                            Refuse(view!=null&&view.Selected?"请取消选中再听写":"请先点聊天输入框");
                        return;
                    }
                    StartIfReady();return;
                }
                if(view==null || now-at>1700){Refuse("焦点已变，未发送");return;}
                if(mode==Stage.Loading||mode==Stage.Finishing)return;
                if(press||drag||!Desktop.KeysUp()||Control.MouseButtons!=MouseButtons.None)return;
                var step=live.Next(view,draft,mode==Stage.Inserting,sendAfterPause,now);
                switch(step.Kind){
                    case LiveDraft.Step.Refuse: Refuse("内容已变，未发送");return;
                    case LiveDraft.Step.Write:
                        if(!Desktop.Apply(w,step))Refuse("写入中断，未发送");
                        break;
                    case LiveDraft.Step.Send:
                        bool sent=Desktop.Apply(w,step);
                        ReleaseEditor();mode=Stage.Idle;UpdateKeys();Invalidate();
                        if(!sent)Info("未发送，请检查草稿");
                        break;
                    case LiveDraft.Step.End:
                        ReleaseEditor();mode=Stage.Idle;UpdateKeys();Invalidate();
                        break;
                    case LiveDraft.Step.Unchanged: nextRead=now+200;break;
                }
            });
        });
    }
    void OnLine(string line) {
        Dictionary<string,string> d;
        try{d=new JavaScriptSerializer().Deserialize<Dictionary<string,string>>(line);}catch{return;}
        string kind,t;
        if(d==null||!d.TryGetValue("type",out kind))return;
        if(!d.TryGetValue("text",out t)||t==null)t="";
        if(kind=="ready"){
            loaded=true;StartIfReady();
        }else if(kind=="error"){
            Info(t.Length==0?"听写失败":t.Substring(0,Math.Min(20,t.Length)));StopWorker();
        }else if(kind=="cancelled" && mode==Stage.Cancelling){ReleaseEditor();mode=Stage.Idle;}
        else if(kind=="listening" && mode==Stage.Loading){
            mode=Stage.Listening;started=DateTime.UtcNow;deadline=started.AddMinutes(3);
        }else if(kind=="partial" && mode==Stage.Listening){
            draft=EditorView.Fold(Desktop.Clean(t));counter="";nextRead=0;
            ProbeEditor();
        }else if(kind=="countdown" && mode==Stage.Listening){
            counter=(t=="1"||t=="2")?t:"";
        }else if(kind=="final" && (mode==Stage.Finishing||mode==Stage.Listening)){
            string reason;d.TryGetValue("reason",out reason);
            sendAfterPause=autoSend && reason=="silence" && mode==Stage.Listening;
            counter="";
            draft=EditorView.Fold(Desktop.Clean(t));
            if(draft.Length==0||reason=="timeout")Info("未听到语音");
            else{mode=Stage.Inserting;deadline=DateTime.UtcNow.AddSeconds(4);nextRead=0;ProbeEditor();}
        }
        UpdateKeys();Invalidate();
    }
    void UpdateTip(){
        tip.SetToolTip(this,"先点聊天输入框，再点听写。"+(autoSend?"停顿 2 秒自动发送整条消息。":"停顿 2 秒保留草稿。")+
            "\n手动点停止只留草稿。"+(shortcut?"\nCtrl + Alt + M 切换，Esc 取消。":"")+"\n拖动可移位，右键可设置或退出。");
    }
    void TickUI(){
        if(disposedApp||menu.Visible)return;
        DateTime now=DateTime.UtcNow;
        IntPtr w=Desktop.GetForegroundWindow();
        if(w!=client && client!=IntPtr.Zero){
            CancelDrag();Abort();Unbind();client=IntPtr.Zero;
        }
        if(mode==Stage.Cancelling && now>deadline){StopWorker();mode=Stage.Idle;UpdateKeys();}
        if(mode==Stage.Notice && now>deadline){mode=Stage.Idle;Invalidate();}
        if((mode==Stage.Idle||mode==Stage.Notice) && worker!=null && (now-lastActive).TotalMinutes>3)StopWorker();
        Desktop.Rect r;
        if(!Desktop.Match(w)||!Desktop.GetWindowRect(w,out r)||r.Width<100||r.Height<65){
            if(client!=IntPtr.Zero){CancelDrag();Abort();Unbind();client=IntPtr.Zero;}
            if(Visible)Hide();
            return;
        }
        if(client!=w){
            client=w;
            shortcut=Desktop.RegisterHotKey(Handle,811,0x4003,(uint)Keys.M);
            UpdateTip();
        }
        lastActive=now;
        // Loading the acoustic model never opens an input device. Only a user command sends "start".
        if(worker==null && mode==Stage.Idle && now>=nextWarmup){
            nextWarmup=now.AddMinutes(3);LoadWorker();
        }
        if(live!=null)ProbeEditor();
        if((mode==Stage.Loading||mode==Stage.Finishing||mode==Stage.Inserting||mode==Stage.Listening) && now>deadline) {
            StopWorker();Info("已超时，听写已停止");
        }
        if(mode==Stage.Listening)Invalidate();
        if(press){
            // Non-activating windows can miss mouse events once the pointer leaves the button.
            if((Control.MouseButtons & MouseButtons.Left)==0)EndPress(false);
            else MovePressed(Cursor.Position);
            return;
        }
        scale=Math.Max(1,(float)Desktop.GetDpiForWindow(w)/96f);
        Rectangle frame=Frame(w,r);
        int width=Math.Min(frame.Width-8,P(WidthUnits())),height=P(36);
        if(width<P(59)||frame.Height<height+8){if(Visible)Hide();return;}
        if(Width!=width||Height!=height){
            Size=new Size(width,height);
            using(GraphicsPath gp=Round(width,height)) {
                var old=Region;Region=new Region(gp);if(old!=null)old.Dispose();
            }
        }
        Point want=SavedLocation(frame,Size);
        if(Location!=want)Location=want;
        if(!Visible)Show();
    }
    int P(int val){return (int)Math.Round(val*scale);}
    static GraphicsPath Round(int w,int h){
        var p=new GraphicsPath();p.AddArc(0,0,h,h,90,180);p.AddArc(w-h,0,h,h,270,180);p.CloseFigure();return p;
    }
    int WidthUnits(){
        if(mode==Stage.Idle)return 77;
        if(mode==Stage.Listening)return 130;
        if(mode==Stage.Notice)return Math.Min(340,55+14*notice.Length);
        return 111;
    }
    protected override void OnMouseEnter(EventArgs e){over=true;Invalidate();base.OnMouseEnter(e);}
    protected override void OnMouseLeave(EventArgs e){over=false;Invalidate();base.OnMouseLeave(e);}
    protected override void OnMouseDown(MouseEventArgs e){
        if(e.Button==MouseButtons.Left){first=Cursor.Position;origin=Location;press=true;Capture=true;}
        base.OnMouseDown(e);
    }
    void MovePressed(Point pt){
        if(Math.Abs(pt.X-first.X)+Math.Abs(pt.Y-first.Y)>=P(4))drag=true;
        if(!drag)return;
        Desktop.Rect r;
        if(Desktop.GetWindowRect(client,out r))
            Location=ClampPosition(Frame(client,r),new Point(origin.X+pt.X-first.X,origin.Y+pt.Y-first.Y),Size);
    }
    void EndPress(bool allowClick){
        MovePressed(Cursor.Position);
        bool moved=drag;
        CancelDrag();
        if(moved){
            Desktop.Rect r;
            if(ActiveClient()&&Desktop.GetWindowRect(client,out r))
                StoreDrop(Frame(client,r),Location,Size);
        }else if(allowClick)Toggle();
    }
    protected override void OnMouseMove(MouseEventArgs e){
        if(press)MovePressed(Cursor.Position);
        base.OnMouseMove(e);
    }
    protected override void OnMouseUp(MouseEventArgs e){
        if(e.Button==MouseButtons.Left && press)EndPress(ClientRectangle.Contains(e.Location));
        base.OnMouseUp(e);
    }
    protected override void OnPaint(PaintEventArgs e){
        bool recording=mode==Stage.Listening;
        var g=e.Graphics;
        g.SmoothingMode=SmoothingMode.AntiAlias;
        g.Clear(recording?Color.FromArgb(151,36,59):over?Color.FromArgb(37,83,196):Color.FromArgb(31,43,70));
        int h=ClientSize.Height;
        using(var pen=new Pen(Color.White,1.55f*scale)){
            pen.StartCap=pen.EndCap=LineCap.Round;
            if(recording){
                float glow=(float)Math.Sin((DateTime.UtcNow-started).TotalMilliseconds/230)*1.4f;
                using(var b=new SolidBrush(Color.FromArgb(190,255,138,155)))
                    g.FillEllipse(b,(10-glow)*scale,(9-glow)*scale,(18+glow*2)*scale,(18+glow*2)*scale);
                g.FillRectangle(Brushes.White,P(15),P(14),P(8),P(8));
            }else{
                g.DrawArc(pen,P(13),P(12),P(12),P(11),0,180);
                g.DrawLine(pen,P(19),P(23),P(19),P(26));
                g.DrawLine(pen,P(16),P(26),P(22),P(26));
                using(var gp=Round(P(12),P(6))) {
                    using(var mat=new Matrix(0,1,-1,0,P(22),P(9)))gp.Transform(mat);
                    g.DrawPath(pen,gp);
                }
            }
        }
        string label=mode==Stage.Idle?"听写":mode==Stage.Loading?"准备中…":mode==Stage.Cancelling?"已取消":
            mode==Stage.Notice?notice:recording?(counter.Length>0?counter+(autoSend?" 秒后发送":" 秒后停止"):"停止  "+(DateTime.UtcNow-started).ToString(@"m\:ss")):"确认中…";
        using(var font=new Font("Microsoft YaHei UI",13*scale,FontStyle.Regular,GraphicsUnit.Pixel))
            TextRenderer.DrawText(g,label,font,new Rectangle(P(32),0,Width-P(39),h),Color.White,
                TextFormatFlags.VerticalCenter|TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis);
    }
    [STAThread] static int Main(string[] args){
        Desktop.SetProcessDpiAwarenessContext((IntPtr)(-4));
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if(args.Length==1 && args[0]=="--check-drag"){
            string test=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"pos-test-"+Guid.NewGuid().ToString("N")+".txt");
            try{
                foreach(float dpi in new float[]{1f,1.25f,1.5f,2f}){
                    var view=new Rectangle(-1540,52,1360,860);
                    var drop=new Point(-1271,274);
                    Size size=new Size((int)(77*dpi),(int)(36*dpi));
                    using(var f=new MicBar(test)){
                        f.timer.Stop();f.scale=dpi;
                        f.StoreDrop(view,drop,size);
                        f.Shutdown();
                    }
                    using(var g=new MicBar(test)){
                        g.timer.Stop();g.scale=dpi;
                        var restored=g.SavedLocation(view,size);
                        if(Math.Abs(restored.X-drop.X)>1 || Math.Abs(restored.Y-drop.Y)>1)return 21;
                        Rectangle smaller=new Rectangle(45,90,650,400);
                        if(!smaller.Contains(new Rectangle(g.SavedLocation(smaller,size),size)))return 22;
                        var edgeDrop=g.ClampPosition(view,new Point(5000,-9000),size);
                        if(!view.Contains(new Rectangle(edgeDrop,size)))return 23;
                        if(g.SavedLocation(view,size)!=restored)return 24;
                        g.Shutdown();
                    }
                }
                Console.WriteLine("Drag/drop persistence, clamping and resizing passed at 100, 125, 150, 200 percent.");
                return 0;
            }finally{
                if(File.Exists(test))File.Delete(test);
                if(File.Exists(test+".new"))File.Delete(test+".new");
            }
        }
        if(args.Length==1 && args[0]=="--status"){
            bool foreground=Desktop.Match(Desktop.GetForegroundWindow());
            IntPtr existing=Desktop.FindWindow(null,prefix);
            Desktop.Rect status;
            if(existing==IntPtr.Zero||!Desktop.GetWindowRect(existing,out status))return 31;
            var visible=Desktop.IsWindowVisible(existing);
            Console.WriteLine("Codex foreground: "+foreground+"; visible: "+visible+"; size: "+status.Width+" x "+status.Height+"; within display: "+Screen.FromHandle(existing).WorkingArea.Contains(new Rectangle(status.Left,status.Top,status.Width,status.Height)));
            if(visible!=foreground)return 32;
            return 0;
        }
        if(args.Length==1 && args[0]=="--check-engine"){
            var info=WorkerArgs(AppDomain.CurrentDomain.BaseDirectory,"");
            using(var p=Process.Start(info)){
                try{
                    var read=p.StandardOutput.ReadLineAsync();
                    if(!read.Wait(30000))return 11;
                    var line=read.Result;
                    if(line==null)return 12;
                    var d=new JavaScriptSerializer().Deserialize<Dictionary<string,string>>(line);
                    if(d["type"]!="ready")return 13;
                    WriteCommand(p,"quit");
                    if(!p.WaitForExit(4000))return 14;
                    Console.WriteLine("Local recognition engine ready, no microphone opened.");
                    return p.ExitCode;
                } finally {if(!p.HasExited)p.Kill();}
            }
        }
        if(args.Length>0 && args[0]=="--check"){
            bool clientFound=false;
            foreach(string name in new[]{"ChatGPT","Codex"}){
                foreach(Process p in Process.GetProcessesByName(name)){
                    try{if(Desktop.IsClient((uint)p.Id))clientFound=true;}catch{}
                    p.Dispose();
                }
            }
            Console.WriteLine("Client package recognized: "+clientFound);
            if(!clientFound)return 2;
            if(Desktop.Clean(" 中文\r\n测试\u001b ")!="中文 测试"||!File.Exists(Python))return 3;
            using(var f=new MicBar()){
                f.timer.Stop();
                f.scale=1.5f;
                foreach(Stage stage in new Stage[]{Stage.Idle,Stage.Loading,Stage.Listening,Stage.Notice}){
                    f.mode=stage;f.counter="2";f.notice="未检测到声音";
                    f.started=DateTime.UtcNow;
                    f.Size=new Size(f.P(f.WidthUnits()),f.P(36));
                    using(var bmp=new Bitmap(f.Width,f.Height)){
                        f.DrawToBitmap(bmp,f.ClientRectangle);
                        if(args.Length==2 && Directory.Exists(args[1]))
                            bmp.Save(Path.Combine(args[1],"dictation-"+stage+".png"),System.Drawing.Imaging.ImageFormat.Png);
                    }
                }
                f.Shutdown();
            }
            Console.WriteLine("Render and text formatting OK");
            return 0;
        }
        bool first;
        using(var mutex=new Mutex(true,@"Local\CodexChineseDictation_91e2",out first)){
            if(!first)return 0;
            using(var bar=new MicBar()){Application.Run();bar.Shutdown();}
        }
        return 0;
    }
}
