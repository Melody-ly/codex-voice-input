using System;
using System.Text;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using Step=LiveDraft.Step;

sealed class TestDraft {
    static void Check(bool ok,string reason){if(!ok)throw new Exception(reason);}
    static LiveDraft Make(string text,string pre){
        var d=new LiveDraft();
        Check(d.Begin(new EditorView("input",text,pre)),"editor open");
        return d;
    }
    static void EditTest(string prefix,string suffix,bool send) {
        var d=Make(prefix+suffix,prefix);
        string typed="",rendered=prefix+suffix;
        long t=100;
        int commits=0;
        foreach(string target in new[]{"请","请打开","请打开计","请打开记","请打开计算器","请打开计算器","请打开计算器计算十二","请打开计算器计算十二乘以七"}){
            var v=new EditorView("input",rendered,prefix+typed);
            var a=d.Next(v,target,false,false,t);
            if(a.Kind==Step.Write){
                Check(a.Erase<=typed.Length,"existing characters overwritten");
                typed=typed.Substring(0,typed.Length-a.Erase)+a.Insert;
                Check(d.Next(v,target,false,false,t+20).Kind==Step.Wait,"double injection before echo");
                rendered=prefix+typed+suffix;commits++;
            } else Check(a.Kind==Step.Unchanged,"partial submitted");
            Check(rendered==prefix+target+suffix,"out of order");
            t+=210;
        }
        var p=new EditorView("input",rendered,prefix+typed);
        Check(commits==7,"duplicate");
        if(send){
            Check(d.Next(p,typed,true,true,t).Kind==Step.Wait,"freshness check");
            Check(d.Next(p,typed,true,true,t+140).Kind==Step.Send,"auto-send");
            Check(d.Next(p,typed,true,true,t+310).Kind==Step.Refuse,"duplicate Enter");
        } else Check(d.Next(p,typed,true,false,t).Kind==Step.End,"manual stop must not send");
    }
    static void Main(){
        EditTest("","",true);
        EditTest("已有草稿。","",true);
        EditTest("前半段","后半段",true);
        EditTest("已有草稿。","",false);
        foreach(var change in new EditorView[]{new EditorView("different","你好"),null,new EditorView("input","你改了"),new EditorView("input","你好","你"),new EditorView("input","你好",null,true)}){
            var d=Make("","");
            Check(d.Next(new EditorView("input","",""),"你好",false,false,100).Kind==Step.Write,"initial");
            Check(d.Next(new EditorView("input","你好","你好"),"你好",false,false,320).Kind==Step.Unchanged,"echo");
            Check(d.Next(change,"你好",true,true,410).Kind==Step.Refuse,"unexpectedly accepted changed context");
        }
        var blank=Make("已有草稿","已有草稿");
        Check(blank.Next(new EditorView("input","已有草稿"),"",true,true,10).Kind==Step.End,"silence submitted");
        var x=Make("","");
        x.Cancel();Check(x.Next(new EditorView("input",""),"不应发送",true,true,2000).Kind==Step.Refuse,"cancelled submitted");
        var lag=Make("","");
        Check(lag.Next(new EditorView("input",""),"延迟",true,true,100).Kind==Step.Write,"initial final");
        Check(lag.Next(new EditorView("input",""),"延迟",true,true,2000).Kind==Step.Refuse,"missing echo submitted");
        var blank2=Make("","");
        Check(blank2.Next(new EditorView("input",""),"。。",true,true,60).Kind==Step.End,"punctuation submitted");
        Check(!new LiveDraft().Begin(new EditorView("input","text","",true)),"selection overwritten");
        var noCursor=Make("","");
        noCursor.Next(new EditorView("input",""),"测试",false,false,10);
        Check(noCursor.Next(new EditorView("input","测试"),"测试",true,true,360).Kind==Step.Refuse,"unknown caret submitted");
        var noErase=Make("","");
        noErase.Next(new EditorView("input",""),"测试",false,false,10);
        Check(noErase.Next(new EditorView("input","测试"),"测算",true,true,360).Kind==Step.Refuse,"unknown caret erased");
        Console.WriteLine("PASS live transcription, suffix correction, existing drafts, one auto-submit, manual stop, abort, focus and caret changes, no text, late echo.");
    }
}
