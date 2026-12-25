using System;
using System.Globalization;
using System.Text;
using System.Windows.Automation;

// Only the editor that was explicitly selected for this recording is eligible to receive text.
// Neither UIA values nor recognition results go to a log, the clipboard or a file.
sealed class EditorView {
    public string Id,Text;
    public bool Selected;
    public string Before;
    public EditorView(string id,string text,string before=null,bool selection=false){
        Id=id;Text=Fold(text);Before=before==null?null:Fold(before);Selected=selection;
    }
    public static string Fold(string value){
        var sb=new StringBuilder();
        foreach(char c in value??""){
            if(c=='\r'||c=='\n'||c=='\u200B'||c=='\uFEFF'||c=='\uFFFC')continue;
            sb.Append(c=='\u00a0'||c=='\u202f'?' ':c);
        }
        return sb.ToString();
    }
}

static class Composer {
    static bool IsEditor(AutomationElement el,Desktop.Rect win) {
        var a=el.Current;
        if(!a.IsEnabled||a.IsPassword||a.IsOffscreen)return false;
        string cls=a.ClassName??"";
        bool pm=cls.IndexOf("ProseMirror",StringComparison.OrdinalIgnoreCase)>=0;
        var b=a.BoundingRectangle;
        if(b.IsEmpty || b.Width<60 || b.Height<9 || b.Right<win.Left || b.Left>win.Right ||
                b.Bottom<win.Top || b.Top>win.Bottom)return false;
        if(pm)return b.Bottom>win.Top+win.Height*0.35;
        if(a.ControlType!=ControlType.Edit || b.Width<Math.Min(210,win.Width*0.30))return false;
        // Some Chromium versions omit the CSS class. In that case require a multiline
        // edit in the composer area. Never accept a browser document, search box or terminal.
        string aria=null;
        try{
            var prop=AutomationProperty.LookupById(30102);
            aria=prop==null?"":el.GetCurrentPropertyValue(prop,true) as string;
        }catch(ArgumentException){}
        return (aria??"").IndexOf("multiline=true",StringComparison.OrdinalIgnoreCase)>=0 &&
               b.Bottom>win.Top+win.Height*0.5 && b.Width>=Math.Min(390,win.Width*0.47) &&
               (bool)el.GetCurrentPropertyValue(AutomationElement.IsTextPatternAvailableProperty) &&
               cls.IndexOf("search",StringComparison.OrdinalIgnoreCase)<0 &&
               cls.IndexOf("terminal",StringComparison.OrdinalIgnoreCase)<0 &&
               cls.IndexOf("textarea",StringComparison.OrdinalIgnoreCase)<0;
    }
    static AutomationElement Focused(Desktop.Rect bounds) {
        var e=AutomationElement.FocusedElement;
        for(int i=0;i<4 && e!=null;i++){
            if(IsEditor(e,bounds))return e;
            var type=e.Current.ControlType;
            if(type==ControlType.Document || type==ControlType.Window || type==ControlType.Edit)break;
            e=TreeWalker.RawViewWalker.GetParent(e);
        }
        return null;
    }
    static string IdOf(AutomationElement el){
        int[] id=el.GetRuntimeId();
        if(id==null||id.Length==0)return null;
        return el.Current.ProcessId.ToString()+":"+String.Join(".",id);
    }
    static EditorView ReadEditor(AutomationElement e) {
        var id=IdOf(e);
        if(id==null)return null;
        object x;string text=null, before=null;bool selected=false;
        if(e.TryGetCurrentPattern(TextPattern.Pattern,out x)){
            try{
                var pattern=(TextPattern)x;
                var doc=pattern.DocumentRange;
                string raw=doc.GetText(32769);
                if(raw.Length>32768)return null;
                text=raw;
                var ranges=pattern.GetSelection();
                if(ranges.Length>0){
                    selected=ranges.Length>1 || ranges[0].GetText(1).Length>0;
                    if(!selected){
                        var prefix=doc.Clone();
                        prefix.MoveEndpointByRange(System.Windows.Automation.Text.TextPatternRangeEndpoint.End,
                            ranges[0],System.Windows.Automation.Text.TextPatternRangeEndpoint.Start);
                        before=prefix.GetText(32769);
                    }
                }
            }catch{before=null;}
        }
        if((text==null||text.Length==0) && e.TryGetCurrentPattern(ValuePattern.Pattern,out x)){
            var value=((ValuePattern)x).Current;
            if(value.IsReadOnly)return null;
            string v=value.Value;
            if(text==null||text.Length==0)text=v;
        }
        if(text==null||text.Length>32768)return null;
        if(before!=null && !EditorView.Fold(text).StartsWith(EditorView.Fold(before),StringComparison.Ordinal))before=null;
        return new EditorView(id,text,before,selected);
    }
    public static EditorView Read(IntPtr target){
        try{
            Desktop.Rect bounds;
            if(target==IntPtr.Zero || Desktop.GetForegroundWindow()!=target || !Desktop.Match(target) ||
               !Desktop.GetWindowRect(target,out bounds))return null;
            var e=Focused(bounds);
            if(e==null)return null;
            var view=ReadEditor(e);
            if(Desktop.GetForegroundWindow()!=target)return null;
            return view;
        }catch{return null;}
    }
}

// Compare each revision with the last text confirmed in the composer. A correction
// may replace only the suffix of our own dictated span. Never select the whole draft.
sealed class LiveDraft {
    public enum Step { Wait, Unchanged, Write, Send, End, Refuse }
    public struct Action {
        public Step Kind; public int Erase; public string Insert;
        public Action(Step kind,int erase=0,string insert=""){Kind=kind;Erase=erase;Insert=insert;}
    }
    string editor, prefix, suffix, sent="";
    bool awaiting, closed;
    long wroteAt, confirmAt;
    public bool Ready {get{return editor!=null&&!closed;}}
    public bool Begin(EditorView view) {
        if(view==null||view.Selected||String.IsNullOrEmpty(view.Id))return false;
        prefix=view.Before??view.Text;
        if(!view.Text.StartsWith(prefix,StringComparison.Ordinal))return false;
        editor=view.Id;
        suffix=view.Text.Substring(prefix.Length);
        return true;
    }
    static int Prefix(string a,string b) {
        int n=0;
        while(n<a.Length&&n<b.Length&&a[n]==b[n])n++;
        if(n>0&&n<a.Length&&Char.IsLowSurrogate(a[n]))n--;
        return n;
    }
    static bool HasWords(string text){
        foreach(char c in text)if(Char.IsLetterOrDigit(c))return true;
        return false;
    }
    public Action Next(EditorView v,string desired,bool final,bool send,long ms) {
        if(!Ready || v==null || v.Selected || v.Id!=editor || desired.Length>6000)return End(Step.Refuse);
        var expected=prefix+sent+suffix;
        if(v.Text!=expected){
            if(awaiting && ms-wroteAt<1500)return new Action(Step.Wait);
            return End(Step.Refuse);
        }
        if(v.Before!=null && v.Before!=prefix+sent){
            if(awaiting && ms-wroteAt<950)return new Action(Step.Wait);
            return End(Step.Refuse);
        }
        awaiting=false;
        if(final && !HasWords(desired))return End(Step.End);
        if(sent!=desired) {
            int keep=Prefix(sent,desired);
            if(keep<sent.Length && v.Before==null)return End(Step.Refuse);
            if(!final && keep<sent.Length && desired.Length==0)return new Action(Step.Wait);
            var remove=StringInfo.ParseCombiningCharacters(sent.Substring(keep)).Length;
            if(remove>0 && (sent.Substring(keep).IndexOfAny(new[]{'\r','\n'})>=0))return End(Step.Refuse);
            sent=desired;
            wroteAt=ms;awaiting=true;confirmAt=0;
            return new Action(Step.Write,remove,desired.Substring(keep));
        }
        if(!final)return new Action(Step.Unchanged);
        if(!send)return End(Step.End);
        if(v.Before==null)return End(Step.Refuse);
        // Only a nonempty, fully echoed result can submit. Require an independent fresh
        // focused-editor check once Chromium has processed the last input batch.
        if(confirmAt==0){confirmAt=ms+90;return new Action(Step.Wait);}
        if(ms<confirmAt||ms-wroteAt<130)return new Action(Step.Wait);
        return End(Step.Send);
    }
    Action End(Step s){Cancel();return new Action(s);}
    public void Cancel(){closed=true;editor=prefix=suffix=sent=null;}
}
