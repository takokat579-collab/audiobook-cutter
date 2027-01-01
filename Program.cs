using System;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Drawing;
using System.Windows.Forms;
using System.Media;
using System.Linq;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;
using NAudio.Wave;

class Cutter : Form, IMessageFilter {
    class Cue {
        public double A,B;
        public string Text,Key;
        public Cue(double a,double b,string s){A=a;B=b;Text=s;Key=Norm(s);}
    }
    static string Norm(string text){
        string s=text.Normalize().ToLowerInvariant();
        char[] chars=new char[s.Length];int n=0;bool gap=false;
        for(int i=0;i<s.Length;i++){
            char ch=s[i];
            if(ch=='ـ'||(ch>='\u064B'&&ch<='\u065F')||ch=='\u0670')continue;
            if(ch=='أ'||ch=='إ'||ch=='آ')ch='ا';else if(ch=='ё')ch='е';
            if(!char.IsLetterOrDigit(ch)){
                var kind=char.GetUnicodeCategory(ch);
                if(kind!=UnicodeCategory.NonSpacingMark&&kind!=UnicodeCategory.SpacingCombiningMark&&kind!=UnicodeCategory.EnclosingMark&&kind!=UnicodeCategory.LetterNumber&&kind!=UnicodeCategory.OtherNumber){gap=n!=0;continue;}
            }
            if(gap)chars[n++]=' ';gap=false;chars[n++]=ch;
        }
        return new string(chars,0,n);
    }
    static double Timestamp(string line,int i){
        int h=(line[i]-48)*10+line[i+1]-48,m=(line[i+3]-48)*10+line[i+4]-48;
        int sec=(line[i+6]-48)*10+line[i+7]-48,ms=(line[i+9]-48)*100+(line[i+10]-48)*10+line[i+11]-48;
        return h*3600+m*60+sec+ms*.001;
    }
    static string Clock(double t){return TimeSpan.FromSeconds(t).ToString(@"hh\:mm\:ss\.fff");}
    static string Root=AppDomain.CurrentDomain.BaseDirectory;
    string data, clips=Path.Combine(Root,"Clips");
    Panel home=new Panel();
    Label progress=new Label();
    Button add,again;
    CheckBox manual=new CheckBox();
    bool timed;
    int[] peaks;
    class SmoothList:ListView {public SmoothList(){DoubleBuffered=true;}}
    readonly ListViewItem[] rowCache=new ListViewItem[48];
    List<Cue> visibleRows=new List<Cue>();
    class WaveJob {
        public string file;public long first,last,frames;public int channels,width,version;
    }
    readonly object waveLock=new object();
    WaveJob pending;
    volatile int version;
    volatile bool running;
    readonly WaveCache cache=new WaveCache();
    sealed class WaveCache {
        const int Frames=32768,Step=32,Capacity=384;
        readonly Dictionary<long,ushort[]> tiles=new Dictionary<long,ushort[]>();
        readonly Queue<long> keys=new Queue<long>();
        readonly byte[] block=new byte[Frames*4];
        readonly short[] samples=new short[Frames*2];
        string current;long loaded=-1;
        public void Clear(){tiles.Clear();keys.Clear();loaded=-1;}
        void Fetch(FileStream input,long tile,int channels,long frames){
            if(loaded==tile)return;
            loaded=-1;
            long pos=tile*Frames;
            int bytes=(int)Math.Min(Frames,frames-pos)*channels*2;
            if(input.Position!=pos*channels*2)input.Position=pos*channels*2;
            for(int i=0;i<bytes;){int n=input.Read(block,i,bytes-i);if(n==0)throw new EndOfStreamException();i+=n;}
            if(bytes<block.Length&&pos+Frames>frames)Array.Clear(block,bytes,block.Length-bytes);
            Buffer.BlockCopy(block,0,samples,0,Frames*channels*2);loaded=tile;
        }
        int Raw(int from,int to){
            int low=0,high=0;
            var s=samples;
            for(int j=from;j<to;j++){
                int v=s[j];
                high=v>high?v:high;low=v<low?v:low;
            }
            return Math.Max(high,-low);
        }
        public int[] Render(WaveJob job,Cutter form){
            if(job.file!=current){Clear();current=job.file;}
            long span=job.last-job.first;
            var result=new int[job.width];
            if(span<=0)return result;
            bool fine=span<job.width*Step*3L;
            FileStream input=null;
            try{
                long tile=-1;ushort[] mins=null;
                for(int x=0;x<job.width;x++){
                    if(form.version!=job.version)return null;
                    long a=job.first+x*span/job.width,b=Math.Max(a+1,job.first+(x+1)*span/job.width);
                    int peak=0;
                    while(a<b){
                        long k=a/Frames;
                        if(tile!=k){
                            tile=k;
                            if(fine||!tiles.TryGetValue(tile,out mins)){
                                if(input==null)input=new FileStream(job.file,FileMode.Open,FileAccess.Read,FileShare.Read,4096,FileOptions.None);
                                Fetch(input,tile,job.channels,job.frames);
                                if(!fine){
                                    if(keys.Count>=Capacity){long oldest=keys.Dequeue();mins=tiles[oldest];tiles.Remove(oldest);}
                                    else mins=new ushort[Frames/Step];
                                    for(int j=0;j<mins.Length;j++)mins[j]=(ushort)Raw(j*Step*job.channels,(j+1)*Step*job.channels);
                                    tiles.Add(tile,mins);keys.Enqueue(tile);
                                }
                            }
                        }
                        int start=(int)(a-tile*Frames),end=(int)Math.Min(Frames,b-tile*Frames);
                        if(fine)peak=Math.Max(peak,Raw(start*job.channels,end*job.channels));
                        else for(int j=start/Step;j<=(end-1)/Step;j++)if(mins[j]>peak)peak=mins[j];
                        a=tile*Frames+end;
                    }
                    result[x]=peak;
                }
                return result;
            }finally{if(input!=null)input.Dispose();}
        }
    }
    void ComputePeaks(){
        var job=new WaveJob{file=Path.Combine(data,"book.pcm"),first=(long)Math.Round(lo*rate),last=(long)Math.Round(hi*rate),
            frames=(long)Math.Round(length*rate),channels=channels,width=wave.Width,version=++version};
        lock(waveLock){pending=job;if(running)return;running=true;}
        Task.Run((Action)Drain);
    }
    void Drain(){
        for(;;){
            WaveJob job;
            lock(waveLock){job=pending;pending=null;if(job==null){running=false;return;}}
            try{
                int[] next=cache.Render(job,this);
                if(next!=null&&job.version==version&&!IsDisposed&&IsHandleCreated)
                    BeginInvoke((Action)(()=>{if(version==job.version&&!IsDisposed){peaks=next;wave.Invalidate();}}));
            }catch(Exception e){
                string error=e.Message;
                try{if(!IsDisposed&&IsHandleCreated)BeginInvoke((Action)(()=>{if(version==job.version)info.Text=error;}));}catch(InvalidOperationException){}
            }
        }
    }
    Label duration,caption,meta;
    CheckBox fast=new CheckBox();
    System.Windows.Forms.Timer debounce=new System.Windows.Forms.Timer{Interval=85};
    HScrollBar scroll=new HScrollBar();
    void WindowAt(double left,double span){
        span=Math.Min(length,span);lo=Math.Max(0,Math.Min(length-span,left));hi=Math.Min(length,lo+span);
        hasWindow=true;ComputePeaks();
        int maximum=Math.Max(0,(int)(length*100)-1),page=Math.Max(1,(int)(span*100));
        if(scroll.Maximum!=maximum)scroll.Maximum=maximum;
        if(scroll.LargeChange!=page)scroll.LargeChange=page;
        scroll.SmallChange=Math.Max(1,scroll.LargeChange/10);scroll.Value=Math.Min(scroll.Maximum,(int)(lo*100));
    }
    int lastA=-10,lastB=-10;
    void ClockChanged(){
        double a=Time(start),b=Time(end);
        if(duration!=null)duration.Text=a>=0&&b>a&&b<=length+.0005?(b-a).ToString("0.000")+" с":"Проверьте время";
        if(!hasWindow||peaks==null||a<0||b<=a){wave.Invalidate();return;}
        int ia=X(a),ib=X(b);
        InvalidateEdge(lastA,ia);InvalidateEdge(lastB,ib);
        lastA=ia;lastB=ib;
    }
    void InvalidateEdge(int before,int after){
        if(before==after)return;
        int left=Math.Max(0,Math.Min(before,after)-8),right=Math.Min(wave.Width,Math.Max(before,after)+9);
        if(right>left)wave.Invalidate(new Rectangle(left,0,right-left,wave.Height));
    }
    void Status(string s){if(progress.Text!=s)progress.Text=s;if(!home.Visible&&info.Text!=s)info.Text=s;}
    readonly Stopwatch elapsed=new Stopwatch();
    readonly System.Windows.Forms.Timer pulse=new System.Windows.Forms.Timer{Interval=250};
    volatile int doneMs;
    volatile int totalMs;
    void RefreshProgress(){
        int total=totalMs,done=doneMs;
        string time="Прошло "+Clock(elapsed.Elapsed.TotalSeconds).Substring(0,8);
        string phase=total<=0?"Подготовка звука":done>=total?"Завершаю обработку":
            done==0?"Whisper  •  Распознаю первые секунды":
            "Whisper  •  "+Math.Min(99,(int)(100.0*done/total))+"%    "+Clock(done/1000.0).Substring(0,8)+" из "+Clock(total/1000.0).Substring(0,8);
        Status(phase+"    |    "+time);
    }

    ComboBox lang=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList};
    string[] codes="auto mix ar ru en de fr es it pt tr uk pl nl sv no da fi cs el he fa ur hi zh ja ko id vi th az kk uz ro hu".Split(' ');
    Button back,cancel;
    bool importing,closing,restoring;
    volatile bool cancelled;
    volatile Process active;
    string logName="book.log";
    string session=Path.Combine(Root,"session.txt"),lastState="";
    System.Windows.Forms.Timer autosave=new System.Windows.Forms.Timer{Interval=1500};
    void Cancel(){
        if(!importing)return;
        cancelled=true;cancel.Enabled=false;pulse.Stop();Status("Отменяю…");
        var p=active;try{if(p!=null&&!p.HasExited)p.Kill();}catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}
    }
    void Check(){if(cancelled)throw new OperationCanceledException();}
    void Zoom(double factor,double pos){
        if(!hasWindow)return;
        double span=Math.Min(length,Math.Max(.05,Math.Min(120,(hi-lo)*factor)));
        WindowAt(lo+pos*(hi-lo-span),span);
    }
    public bool PreFilterMessage(ref Message msg){
        if(msg.Msg!=0x20a||home.Visible||!hasWindow||!ContainsFocus||!Enabled)return false;
        Point pt=wave.PointToClient(Cursor.Position);
        if(!wave.ClientRectangle.Contains(pt))return false;
        double steps=(short)(msg.WParam.ToInt64()>>16)/120.0;
        Safe(()=>Wheel(steps,pt.X/(double)wave.Width,(ModifierKeys&Keys.Control)!=0));return true;
    }
    void Wheel(double steps,double pos,bool zoom){
        if(zoom)Zoom(Math.Pow(1.5,-steps),pos);
        else WindowAt(lo-steps*(hi-lo)*.15,hi-lo);
        info.Text="На экране   "+Clock(lo)+"  —  "+Clock(hi)+"       •       Ctrl + колесо меняет масштаб";
    }
    static void Atomic(string file,string text){
        string temp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{File.WriteAllText(temp,text,Encoding.UTF8);if(File.Exists(file))File.Replace(temp,file,null);else File.Move(temp,file);}
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
    void Remember(){
        if(restoring||data==null||updating||debounce.Enabled)return;
        try{
            int row=list.SelectedIndices.Count==0?-1:list.SelectedIndices[0];
            string state=String.Join("\n",Path.GetFileName(data),sourcePath,search.Text,row.ToString(),start.Text,end.Text,
                lo.ToString("R",CultureInfo.InvariantCulture),hi.ToString("R",CultureInfo.InvariantCulture),clips,preferred.ToString(),
                lang.SelectedIndex.ToString(),fast.Checked.ToString(),manual.Checked.ToString(),logName,
                (list.TopItem==null?0:list.TopItem.Index).ToString());
            if(lastState!=state){Atomic(session,state);lastState=state;}
        }catch(Exception){info.Text="Не удалось сохранить позицию. Проверьте доступ к папке программы.";}
    }
    void ResumeEditor(){
        if(!File.Exists(session))return;
        restoring=true;
        try{
            var v=File.ReadAllLines(session);
            if(v.Length<15||!Regex.IsMatch(v[0],"^[a-fA-F0-9]{32}$")||!Regex.IsMatch(v[13],@"^book[-a-z0-9]*\.log$"))return;
            string dir=Path.Combine(Root,"Cache",v[0]);
            sourcePath=v[1];logName=v[13];search.Text=v[2];var handle=list.Handle;LoadBook(dir);
            int i=int.Parse(v[3]);if(i>=0&&i<list.Items.Count){
                list.Items[i].Selected=true;list.Items[i].Focused=true;
                list.TopItem=list.Items[Math.Min(list.Items.Count-1,int.Parse(v[14]))];
                start.Text=v[4];end.Text=v[5];
                double left=double.Parse(v[6],CultureInfo.InvariantCulture),right=double.Parse(v[7],CultureInfo.InvariantCulture);
                if(right>left&&right-left<=301)WindowAt(left,right-left);
            }
            if(Directory.Exists(v[8]))clips=v[8];preferred=int.Parse(v[9]);
            lang.SelectedIndex=int.Parse(v[10]);fast.Checked=bool.Parse(v[11]);manual.Checked=bool.Parse(v[12]);
            home.Visible=false;info.Text="Правый клик по строке — распознать заново на русском или арабском. F2 — исправить текст.";
        }catch{data=null;home.Visible=true;progress.Text="Последний файл недоступен. Добавьте аудио заново.";}
        finally{restoring=false;}
    }

    async void RetryCue(string language){
        if(busy||timed||list.SelectedIndices.Count==0)return;
        var item=list.Items[list.SelectedIndices[0]];var c=(Cue)item.Tag;
        if(!cues.Contains(c)){MessageBox.Show("Сбросьте поиск и выберите одну фразу.");return;}
        string temp=Path.Combine(data,Guid.NewGuid().ToString("N")+".wav");
        try{
            Stop();Remember();busy=importing=true;cancelled=false;
            home.Visible=true;home.BringToFront();back.Visible=add.Enabled=manual.Enabled=fast.Enabled=lang.Enabled=false;
            cancel.Visible=cancel.Enabled=true;
            totalMs=(int)Math.Round((c.B-c.A)*1000);doneMs=0;elapsed.Restart();RefreshProgress();pulse.Start();
            var value=await Task.Run(()=>{
                using(var input=new Slice(data,rate,channels,c.A,c.B))
                using(var raw=new RawSourceWaveStream(input,new WaveFormat(rate,channels)))
                using(var res=new MediaFoundationResampler(raw,new WaveFormat(16000,1)))WaveFileWriter.CreateWaveFile(temp,res);
                return String.Join(" ",Speech(temp,language,false,0,totalMs).Select(x=>x.Text));
            });
            Check();pulse.Stop();home.Visible=false;
            if(String.IsNullOrWhiteSpace(value)){info.Text="Речь не распознана. Попробуйте F2.";return;}
            if(MessageBox.Show(this,value+"\n\nЗаменить текст выбранной строки?","Результат распознавания",MessageBoxButtons.YesNo)==DialogResult.Yes){
                Atomic(Path.Combine(data,logName),string.Join(Environment.NewLine,cues.Select(x=>"["+Clock(x.A)+" --> "+Clock(x.B)+"] "+(x==c?value:x.Text))));
                c.Text=value;c.Key=Norm(value);item.SubItems[2].Text=value;item.ToolTipText=value;list.Invalidate();note.Text=value;note.RightToLeft=Arabic(value)?RightToLeft.Yes:RightToLeft.No;
            }
        }catch(Exception e){if(!cancelled)MessageBox.Show(e.Message);}
        finally{
            try{if(File.Exists(temp))File.Delete(temp);}catch(IOException){}
            pulse.Stop();elapsed.Stop();home.Visible=cancel.Visible=busy=importing=cancelled=false;
            add.Enabled=manual.Enabled=back.Visible=true;fast.Enabled=lang.Enabled=!manual.Checked;
            if(closing)Close();
        }
    }
    static bool Repeats(List<Cue> rows){
        for(int i=3;i<rows.Count;i++)if(rows[i].Key.Length>2&&rows[i].Key==rows[i-1].Key&&rows[i].Key==rows[i-2].Key&&rows[i].Key==rows[i-3].Key)return true;
        return false;
    }
    static bool BrokenLog(string path){
        if(!File.Exists(path))return true;
        string prev="";int n=0;
        foreach(string row in File.ReadLines(path)){
            int p=row.IndexOf(']');if(p<0)continue;
            string key=Norm(row.Substring(p+1));n=key==prev?n+1:1;prev=key;
            if(n>=4&&key.Length>2)return true;
        }
        return false;
    }
    void EditText(){
        if(busy||timed||list.SelectedIndices.Count==0)return;
        var item=list.Items[list.SelectedIndices[0]];var c=(Cue)item.Tag;
        if(!cues.Contains(c)){MessageBox.Show("Сбросьте поиск и выберите одну фразу.");return;}
        using(var f=new Form{Text="Исправить текст",ClientSize=new Size(650,170),StartPosition=FormStartPosition.CenterParent,Font=Font,MinimizeBox=false,MaximizeBox=false,FormBorderStyle=FormBorderStyle.FixedDialog}){
            var box=new TextBox{Multiline=true,Bounds=new Rectangle(12,12,626,100),Text=c.Text,Font=new Font("Segoe UI",13),RightToLeft=Arabic(c.Text)?RightToLeft.Yes:RightToLeft.No};
            var ok=new Button{Text="Сохранить",Bounds=new Rectangle(495,122,143,36),DialogResult=DialogResult.OK};
            f.Controls.Add(box);f.Controls.Add(ok);if(f.ShowDialog(this)!=DialogResult.OK)return;
            string value=Regex.Replace(box.Text,@"\s+"," ").Trim();if(value.Length==0)return;
            Atomic(Path.Combine(data,logName),string.Join(Environment.NewLine,cues.Select(x=>"["+Clock(x.A)+" --> "+Clock(x.B)+"] "+(x==c?value:x.Text))));
            c.Text=value;c.Key=Norm(value);item.SubItems[2].Text=value;item.ToolTipText=value;list.Invalidate();note.Text=value;
        }
    }
    static bool Arabic(string text){return Regex.IsMatch(text,@"^[^\p{L}]*[\u0600-\u06FF]");}
    void Home(){
        pulse.Tick+=(o,e)=>{if(pulse.Enabled)RefreshProgress();};
        Disposed+=(o,e)=>pulse.Dispose();
        home.Dock=DockStyle.Fill;home.BackColor=BackColor;Controls.Add(home);home.BringToFront();
        var card=new Panel{Bounds=new Rectangle(155,68,682,584),BackColor=Color.White};home.Controls.Add(card);
        Action<string,int,int,float,Color,bool> label=(txt,y,h,size,color,bold)=>card.Controls.Add(new Label{
            Text=txt,Bounds=new Rectangle(5,y,672,h),TextAlign=ContentAlignment.MiddleCenter,ForeColor=color,
            Font=new Font("Segoe UI",size,bold?FontStyle.Bold:FontStyle.Regular)});
        card.Paint+=(o,e)=>{
            int[] bars={4,7,12,6,16,24,10,19,31,15,8,21,13,6,10,5,3};
            using(var pen=new Pen(teal,5)){pen.StartCap=pen.EndCap=System.Drawing.Drawing2D.LineCap.Round;
                for(int i=0;i<bars.Length;i++)e.Graphics.DrawLine(pen,269+i*9,70-bars[i],269+i*9,70+bars[i]);}
        };
        label("AudioBook Cutter",115,54,24,ink,true);
        label("Ищите слова и вырезайте фрагменты из песен, книг и подкастов",170,34,11,muted,false);
        add=new Button{Text="Добавить аудио",Bounds=new Rectangle(151,230,380,72),BackColor=teal,ForeColor=Color.White,
            Font=new Font("Segoe UI",17,FontStyle.Bold),Cursor=Cursors.Hand,FlatStyle=FlatStyle.Flat};
        add.FlatAppearance.BorderSize=0;add.Click+=(o,e)=>Import();card.Controls.Add(add);
        label("MP3   ·   WAV   ·   M4A   ·   FLAC   ·   OGG   ·   OPUS   ·   AIFF   и другие",312,30,10,muted,false);
        lang.Items.AddRange("Автоопределение|Арабский + русский • уроки|Арабский|Русский|Английский|Немецкий|Французский|Испанский|Итальянский|Португальский|Турецкий|Украинский|Польский|Нидерландский|Шведский|Норвежский|Датский|Финский|Чешский|Греческий|Иврит|Персидский|Урду|Хинди|Китайский|Японский|Корейский|Индонезийский|Вьетнамский|Тайский|Азербайджанский|Казахский|Узбекский|Румынский|Венгерский".Split('|'));
        lang.SelectedIndex=0;lang.Bounds=new Rectangle(244,355,287,32);card.Controls.Add(lang);
        card.Controls.Add(new Label{Text="Язык речи",Bounds=new Rectangle(151,357,92,25)});
        manual.Text="Только обрезка";manual.AutoSize=true;manual.Location=new Point(151,398);card.Controls.Add(manual);
        fast.Text="Быстрое распознавание";fast.Checked=true;fast.AutoSize=true;fast.Location=new Point(324,398);card.Controls.Add(fast);
        manual.CheckedChanged+=(o,e)=>lang.Enabled=fast.Enabled=!manual.Checked;
        lang.SelectedIndexChanged+=(o,e)=>{if(!restoring){
            fast.Checked=lang.SelectedIndex!=1&&lang.SelectedIndex!=2;
            progress.Text=lang.SelectedIndex==1?"Язык определяется по фрагментам. Обработка займёт больше времени.":"Выберите аудио для работы";
        }};
        label("Для точности снимите галочку «Быстрое распознавание»",425,26,9,muted,false);
        back=Btn("←  Назад",18,16,130,()=>{home.Visible=false;list.Focus();});back.Parent=home;back.Visible=false;
        cancel=Btn("×  Отменить",251,523,180,Cancel);cancel.Parent=card;cancel.Visible=false;
                progress.Bounds=new Rectangle(8,455,666,55);progress.TextAlign=ContentAlignment.MiddleCenter;progress.ForeColor=teal;
        progress.Text="Whisper определит язык автоматически. Аудио остаётся на компьютере.";card.Controls.Add(progress);
        Shown+=(o,e)=>{Application.AddMessageFilter(this);ResumeEditor();if(home.Visible)add.Focus();autosave.Start();};
        autosave.Tick+=(o,e)=>Remember();
        FormClosed+=(o,e)=>{handleBrush.Dispose();ReleaseLayers();version++;Application.RemoveMessageFilter(this);autosave.Dispose();};
    }
    void ShowHome(){if(busy)return;if(debounce.Enabled){debounce.Stop();Filter();}Stop();Remember();back.Visible=data!=null;home.Visible=true;home.BringToFront();progress.Text="Выберите аудио для работы";add.Focus();}
    string title="";
    List<Cue> cues=new List<Cue>();
    int rate=32000,channels=1;
    int stride {get{return channels*2;}}
    double length,lo,hi;
    bool hasWindow;
    WasapiOut player;
    Slice playing;
    sealed class Slice:Stream{
        readonly FileStream stream;readonly long offset,size;
        public Slice(string dir,int hz,int ch,double a,double b){
            offset=(long)Math.Round(a*hz)*ch*2;
            stream=File.OpenRead(Path.Combine(dir,"book.pcm"));stream.Position=offset;
            size=Math.Max(0,Math.Min(stream.Length,(long)Math.Round(b*hz)*ch*2)-offset);
        }
        public override long Length{get{return size;}}
        public override long Position{get{return stream.Position-offset;}set{if(value<0||value>size)throw new ArgumentOutOfRangeException();stream.Position=offset+value;}}
        public override int Read(byte[] buf,int off,int n){return stream.Read(buf,off,(int)Math.Min(n,size-Position));}
        public override long Seek(long x,SeekOrigin origin){Position=(origin==SeekOrigin.Begin?0:origin==SeekOrigin.Current?Position:size)+x;return Position;}
        public override bool CanSeek{get{return true;}}
        public override bool CanRead{get{return true;}}
        public override bool CanWrite{get{return false;}}
        public override void Flush(){}
        public override void Write(byte[] b,int o,int n){throw new NotSupportedException();}
        public override void SetLength(long n){throw new NotSupportedException();}
        protected override void Dispose(bool disposing){if(disposing)stream.Dispose();base.Dispose(disposing);}
    }
    Color ink=Color.FromArgb(26,39,61), teal=Color.FromArgb(0,107,103), muted=Color.FromArgb(79,98,122);
    TextBox search=new TextBox(),start=new TextBox(),end=new TextBox();
    ListView list=new SmoothList();
    Label count,info,book,note;
    PictureBox wave=new PictureBox();
    bool updating=false,busy=false;
    int dragging=0;
    Button play,save;
    T Put<T>(T c,int x,int y,int w,int h) where T:Control {
        c.SetBounds(x,y,w,h);Controls.Add(c);return c;
    }
    Label L(string s,int x,int y,int w,int h,float size,Color col,bool bold=false){
        return Put(new Label{Text=s,ForeColor=col,Font=new Font("Segoe UI",size,bold?FontStyle.Bold:FontStyle.Regular),TextAlign=ContentAlignment.MiddleLeft,AutoEllipsis=true},x,y,w,h);
    }
    Button Btn(string s,int x,int y,int w,Action action,bool dark=false){
        Button b=Put(new Button{Text=s,FlatStyle=FlatStyle.Flat,BackColor=dark?teal:Color.White,ForeColor=dark?Color.White:ink,Cursor=Cursors.Hand},x,y,w,36);
        b.FlatAppearance.BorderColor=dark?teal:Color.FromArgb(202,213,225);
        b.Click+=(o,e)=>Safe(action);return b;
    }
    void Safe(Action a){try{a();}catch(Exception e){MessageBox.Show(this,e.Message,"AudioBook Cutter");}}
    public Cutter(){ Icon=System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Text="AudioBook Cutter   •   3";DoubleBuffered=true;Font=new Font("Segoe UI",10);BackColor=Color.FromArgb(240,244,249);ForeColor=ink;
        ClientSize=new Size(992,708);FormBorderStyle=FormBorderStyle.FixedSingle;MaximizeBox=false;StartPosition=FormStartPosition.CenterScreen;
        AutoScaleMode=AutoScaleMode.None;AutoScroll=true;
        var banner=Put(new Panel{BackColor=ink},0,0,992,82);
        var name=L("AudioBook Cutter",27,5,316,43,19,Color.White,true);name.Parent=banner;
        book=L("",29,45,715,27,10,Color.FromArgb(190,213,224));book.Parent=banner;
        meta=L("",328,14,415,28,10,Color.FromArgb(114,228,203),true);meta.Parent=banner;
        again=Btn("＋  Добавить аудио",770,22,195,ShowHome,true);again.Parent=banner;
        caption=L("Поиск по расшифровке",28,90,440,25,11,ink,true);
        count=L("",660,90,305,25,10,teal,true);count.TextAlign=ContentAlignment.MiddleRight;
        Put(search,29,121,817,34);search.Font=new Font("Segoe UI",13);search.BorderStyle=BorderStyle.FixedSingle;
        debounce.Tick+=(o,e)=>{debounce.Stop();Filter();};
        search.TextChanged+=(o,e)=>{debounce.Stop();debounce.Start();};
        search.KeyDown+=(o,e)=>{if(e.KeyCode==Keys.Enter){debounce.Stop();Filter();e.SuppressKeyPress=true;}};
        Btn("Сбросить",856,117,109,()=>search.Clear());
        Put(list,29,164,936,209);list.View=View.Details;list.GridLines=false;list.FullRowSelect=true;list.MultiSelect=false;list.HideSelection=false;
        list.BorderStyle=BorderStyle.None;list.HeaderStyle=ColumnHeaderStyle.Nonclickable;list.ShowItemToolTips=true;
        list.SmallImageList=new ImageList{ImageSize=new Size(1,28)};
        list.Columns.Add("Начало",115);list.Columns.Add("Конец",115);list.Columns.Add("Текст",679);
        list.VirtualMode=true;
        list.RetrieveVirtualItem+=(o,e)=>{
            var c=visibleRows[e.ItemIndex];
            int slot=e.ItemIndex%rowCache.Length;
            var old=rowCache[slot];
            if(old!=null&&old.Tag==c&&old.SubItems[2].Text==c.Text){e.Item=old;return;}
            var row=new ListViewItem(new[]{Clock(c.A),Clock(c.B),c.Text}){Tag=c,ToolTipText=c.Text};
            if((e.ItemIndex&1)==1)row.BackColor=BackColor;
            rowCache[slot]=row;e.Item=row;
        };
        list.SelectedIndexChanged+=(o,e)=>{if(!updating&&list.SelectedIndices.Count>0)Safe(()=>SelectCue((Cue)list.Items[list.SelectedIndices[0]].Tag));};
        list.DoubleClick+=(o,e)=>Safe(Play);
        var menu=new ContextMenuStrip();
        menu.Items.Add("Распознать на русском",null,(o,e)=>RetryCue("ru"));
        menu.Items.Add("Распознать на арабском",null,(o,e)=>RetryCue("ar"));
        menu.Items.Add("Исправить текст (F2)",null,(o,e)=>Safe(EditText));
        list.MouseDown+=(o,e)=>{if(e.Button==MouseButtons.Right){
            var row=list.GetItemAt(e.X,e.Y);if(row==null||busy||timed)return;
            row.Selected=true;row.Focused=true;menu.Show(list,e.Location);
        }};
        note=L("",28,375,936,31,11,ink,true);
        Put(wave,29,409,936,104);wave.BackColor=ink;wave.Paint+=PaintWave;
        wave.MouseDown+=(o,e)=>{if(!hasWindow)return;
            if(Time(end)<=lo||Time(start)>=hi){
                double at=lo+(hi-lo)*e.X/wave.Width;
                start.Text=Clock(Math.Min(length-.001,at));end.Text=Clock(Math.Min(length,at+Math.Max(.001,(hi-lo)*.15)));
                dragging=2;return;
            }
            dragging=Math.Abs(e.X-X(Time(start)))<Math.Abs(e.X-X(Time(end)))?1:2;MoveEdge(e.X);};
        wave.MouseMove+=(o,e)=>{if(dragging>0&&e.Button==MouseButtons.Left)MoveEdge(e.X);};
        wave.Cursor=Cursors.SizeWE;Put(scroll,29,513,936,17);
        scroll.Scroll+=(o,e)=>{if(hasWindow)WindowAt(e.NewValue/100.0,hi-lo);};
        wave.MouseUp+=(o,e)=>dragging=0;
        L("Начало",29,536,100,24,9,muted,true);L("Конец",357,536,100,24,9,muted,true);
        Put(start,29,564,138,30);Put(end,357,564,138,30);
        foreach(var t in new[]{start,end}){t.Font=new Font("Consolas",12);t.TextChanged+=(o,e)=>ClockChanged();}
        Btn("−0,1",176,558,61,()=>Nudge(start,-.1));Btn("+0,1",241,558,61,()=>Nudge(start,.1));
        Btn("−0,1",505,558,61,()=>Nudge(end,-.1));Btn("+0,1",570,558,61,()=>Nudge(end,.1));
        L("Длительность",677,536,151,24,9,muted,true);
        duration=L("",677,560,144,31,13,teal,true);
        Btn("−",842,557,55,()=>Zoom(2,.5));
        Btn("+",906,557,59,()=>Zoom(.5,.5));
        Btn("Текст • F2",450,616,119,EditText);
        list.KeyDown+=(o,e)=>{if(e.KeyCode==Keys.F2)Safe(EditText);};
        play=Btn("▶   Слушать",29,616,147,Play,true);Btn("Стоп",185,616,80,Stop);
        Btn("Вернуть границы",274,616,170,()=>{if(list.SelectedIndices.Count>0)SelectCue((Cue)list.Items[list.SelectedIndices[0]].Tag);});
        Btn("Открыть папку",575,616,180,()=>{Directory.CreateDirectory(clips);Process.Start("explorer.exe","\""+clips+"\"");});
        save=Btn("Сохранить как…",765,616,200,Export,true);
        info=L("Двойной щелчок по строке — прослушать фрагмент.",29,662,936,32,10,muted);
        Home();
        FormClosing+=(o,e)=>{if(debounce.Enabled){debounce.Stop();Filter();}Remember();if(importing){closing=true;Cancel();e.Cancel=e.CloseReason!=CloseReason.WindowsShutDown;return;}if(busy){e.Cancel=true;Status("Дождитесь окончания обработки.");return;}Stop();};
    }
    static double Parse(string t){TimeSpan v;return TimeSpan.TryParse(t.Replace(',','.'),CultureInfo.InvariantCulture,out v)?v.TotalSeconds:-1;}
    static double Time(TextBox b){return Parse(b.Text);}
    void LoadBook(string dir){
        Stop();version++;peaks=null;hasWindow=false;var all=new List<Cue>();string file=Path.Combine(dir,"book.pcm");
        string[] meta=File.ReadAllLines(Path.Combine(dir,"info.txt"));
        int hz=int.Parse(meta[1]),ch=int.Parse(meta[2]);
        double dur=new FileInfo(file).Length/(2.0*ch*hz);
        var rx=new Regex(@"\[(\d+:\d+:\d+[.,]\d+) --> (\d+:\d+:\d+[.,]\d+)\]\s*(.+)");
        string path=Path.Combine(dir,logName);
        foreach(string line in File.ReadLines(path)){
            if(line.Length>32&&line[3]==':'&&line[6]==':'&&line[9]=='.'&&line[20]==':'&&line[23]==':'&&line[26]=='.'&&line[0]=='['&&line[13]==' '&&line[14]=='-'&&line[17]==' '&&line[30]==']'&&line[31]==' '){
                double from=Timestamp(line,1),to=Math.Min(dur,Timestamp(line,18));
                if(from>=0&&to>from)all.Add(new Cue(from,to,line.Substring(32).Trim()));
                continue;
            }
            Match m=rx.Match(line);if(!m.Success)continue;
            double a=Parse(m.Groups[1].Value),b=Math.Min(dur,Parse(m.Groups[2].Value));
            if(b>a&&a>=0)all.Add(new Cue(a,b,m.Groups[3].Value.Trim()));
        }
        timed=all.Count==0;
        if(timed)for(double a=0;a<dur;a+=60)all.Add(new Cue(a,Math.Min(a+60,dur),"Фрагмент "+(all.Count+1)));
        search.Enabled=!timed;
        data=dir;title=meta[0];rate=hz;channels=ch;length=dur;cues=all;
        book.Text=title;
        this.meta.Text=Clock(length).Substring(0,8)+"     /     "+(rate/1000.0).ToString("0.##")+" кГц     /     "+(channels==2?"Стерео":"Моно");
        caption.Text=timed?"Выберите минуту записи":"Поиск по расшифровке";debounce.Stop();
        Filter();
    }
    void Filter(){
        Stop();updating=true;list.BeginUpdate();list.SelectedIndices.Clear();list.VirtualListSize=0;string q=Norm(search.Text);
        var hits=cues;
        if(q.Length!=0){
            hits=new List<Cue>();var exact=new List<Cue>();
            bool multi=q.IndexOf(' ')>=0;
            var splits=new List<int>();
            if(multi)for(int j=1;j<q.Length-1;j++)if(q[j]==' ')splits.Add(j);
            string[] prefixes=splits.Select(j=>q.Substring(0,j)).ToArray(),suffixes=splits.Select(j=>q.Substring(j+1)).ToArray();
            Cue prev=null;bool lastHit=false;
            foreach(var c in cues){
                bool match=c.Key.Contains(q);
                if(match){if(c.Key==q)exact.Add(c);else hits.Add(c);}
                else if(multi&&!lastHit&&prev!=null&&c.A-prev.B<=3){
                    for(int j=0;j<prefixes.Length;j++){
                        if(!prev.Key.EndsWith(prefixes[j],StringComparison.Ordinal)||!c.Key.StartsWith(suffixes[j],StringComparison.Ordinal))continue;
                        var both=new Cue(prev.A,c.B,prev.Text+" "+c.Text);
                        if(both.Key==q)exact.Add(both);else hits.Add(both);break;
                    }
                }
                prev=c;lastHit=match;
            }
            if(exact.Count>0)hits.InsertRange(0,exact);
        }
        Array.Clear(rowCache,0,rowCache.Length);visibleRows=hits;list.VirtualListSize=hits.Count;
        list.EndUpdate();updating=false;count.Text="Найдено: "+hits.Count;
        play.Enabled=hits.Count>0;save.Enabled=hits.Count>0&&!busy;
        if(list.Items.Count>0){list.Items[0].Selected=true;list.Items[0].Focused=true;list.EnsureVisible(0);}
        else{hasWindow=false;version++;peaks=null;wave.Invalidate();start.Clear();end.Clear();note.Text="Попробуйте более короткую фразу";}
    }
    byte[] Read(double a,double b){
        long pos=(long)Math.Round(a*rate);int size=checked((int)(Math.Round(b*rate)-pos)*stride);
        byte[] bytes=new byte[size];using(var f=File.OpenRead(Path.Combine(data,"book.pcm"))){
            f.Position=pos*stride;int k=0;
            while(k<size){int n=f.Read(bytes,k,size-k);if(n==0)throw new EndOfStreamException();k+=n;}
        }return bytes;
    }
    void SelectCue(Cue c){
        Stop();peaks=null;wave.Invalidate();note.RightToLeft=Arabic(c.Text)?RightToLeft.Yes:RightToLeft.No;note.Text=c.Text;lo=Math.Max(0,c.A-2);hi=Math.Min(length,c.B+2);
        start.Text=Clock(c.A);end.Text=Clock(c.B);WindowAt(lo,hi-lo);
    }
    int X(double t){return (int)Math.Round(Math.Min(2,Math.Max(-1,(t-lo)/Math.Max(.001,hi-lo)))*wave.Width);}
    void Nudge(TextBox b,double by){double v=Time(b);if(v>=0)b.Text=Clock(Math.Max(0,Math.Min(length,v+by)));}
    void MoveEdge(int x){
        double v=lo+Math.Max(0,Math.Min(1,x/(double)wave.Width))*(hi-lo);
        if(dragging==1&&v<Time(end))start.Text=Clock(v);
        if(dragging==2&&v>Time(start))end.Text=Clock(v);
    }
    Bitmap mutedLayer,activeLayer;
    int[] rendered;
    readonly SolidBrush handleBrush=new SolidBrush(Color.FromArgb(255,199,95));
    void ReleaseLayers(){
        if(mutedLayer!=null)mutedLayer.Dispose();if(activeLayer!=null)activeLayer.Dispose();
        mutedLayer=activeLayer=null;rendered=null;
    }
    void MakeLayers(int w,int h){
        if(mutedLayer==null||mutedLayer.Width!=w||mutedLayer.Height!=h){
            ReleaseLayers();mutedLayer=new Bitmap(w,h,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);activeLayer=new Bitmap(w,h,System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        }
        var bars=new Rectangle[(w+1)/3];
        int n=0;
        for(int x=1;x<w;x+=3){
            int high=Math.Max(peaks[x-1],Math.Max(peaks[x],peaks[Math.Min(w-1,x+1)]));
            int y=Math.Min(h/2-8,1+high*(h/2-7)/29000);
            bars[n++]=new Rectangle(x-1,h/2-y,2,2*y+1);
        }
        using(var a=Graphics.FromImage(mutedLayer))
        using(var b=Graphics.FromImage(activeLayer))
        using(var line=new SolidBrush(Color.FromArgb(101,233,200)))
        using(var thin=new SolidBrush(Color.FromArgb(100,122,148))){
            a.Clear(ink);b.Clear(Color.FromArgb(23,76,87));
            a.FillRectangles(thin,bars);b.FillRectangles(line,bars);
        }
        rendered=peaks;
    }
    void PaintWave(object o,PaintEventArgs e){
        if(!hasWindow||peaks==null)return;
        int w=wave.Width,h=wave.Height,a=X(Time(start)),b=X(Time(end));
        if(rendered!=peaks)MakeLayers(w,h);lastA=a;lastB=b;
        var g=e.Graphics;
        var area=Rectangle.Intersect(new Rectangle(0,0,w,h),e.ClipRectangle);
        if(area.IsEmpty)return;
        g.DrawImage(mutedLayer,area,area,GraphicsUnit.Pixel);
        int left=Math.Max(area.Left,a),right=Math.Min(area.Right,b);
        if(right>left){
            var rect=new Rectangle(left,0,right-left,h);
            g.DrawImage(activeLayer,rect,rect,GraphicsUnit.Pixel);
        }
        for(int i=0;i<2;i++){
            int x=i==0?a:b;if(x<0||x>w)continue;
            int at=Math.Min(w-2,Math.Max(1,x));g.FillRectangle(handleBrush,at-1,0,2,h);
            g.FillRectangle(handleBrush,at-4,0,9,8);g.FillRectangle(handleBrush,at-4,h-8,9,8);
        }
    }
    void ValidateRange(double a,double b){
        if(a<0||b<=a||b>length+.0005||b-a>300)throw new ArgumentException("Укажите начало и конец в формате чч:мм:сс.ммм. Длина фрагмента — до 5 минут.");
    }
    void Stop(){
        var p=player;player=null;var input=playing;playing=null;
        try{if(p!=null){try{p.Stop();}finally{p.Dispose();}}}finally{if(input!=null)input.Dispose();}
    }
    void Play(){
        Stop();double a=Time(start),b=Time(end);ValidateRange(a,b);
        try{
            playing=new Slice(data,rate,channels,a,b);
            var p=player=new WasapiOut(NAudio.CoreAudioApi.AudioClientShareMode.Shared,true,100);
            p.PlaybackStopped+=(sender,args)=>{
                if(IsDisposed||!IsHandleCreated)return;
                try{BeginInvoke((Action)(()=>{if(player==p){Stop();info.Text=args.Exception==null?"Готово":args.Exception.Message;}}));}catch(InvalidOperationException){}
            };
            p.Init(new RawSourceWaveStream(playing,new WaveFormat(rate,channels)));p.Play();
            info.Text="Прослушивание   "+start.Text+"  —  "+end.Text;
        }catch{Stop();throw;}
    }
    [StructLayout(LayoutKind.Sequential)] struct SF {public long frames;public int rate,channels,format,sections,seekable;}
    [DllImport("sndfile.dll",CallingConvention=CallingConvention.Cdecl,CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern IntPtr sf_wchar_open(string path,int mode,ref SF format);
    [DllImport("sndfile.dll",CallingConvention=CallingConvention.Cdecl)]static extern int sf_close(IntPtr f);
    [DllImport("sndfile.dll",CallingConvention=CallingConvention.Cdecl)]static extern long sf_writef_short(IntPtr f,byte[] buf,long frames);
    [DllImport("sndfile.dll",CallingConvention=CallingConvention.Cdecl)]static extern long sf_readf_short(IntPtr f,[Out]byte[] buf,long frames);
    WaveFormat Decode(string source,string file){
        SF spec=new SF();IntPtr f=sf_wchar_open(source,16,ref spec);
        if(f!=IntPtr.Zero){
            try{
                if(spec.channels<1||spec.channels>2)throw new IOException("Откройте моно или стерео.");
                Space(file,spec.frames*spec.channels*2);
                using(var output=File.Create(file)){
                    byte[] b=new byte[65536*spec.channels*2];long n;
                    while((n=sf_readf_short(f,b,65536))>0){Check();output.Write(b,0,(int)n*spec.channels*2);}
                    if(output.Length==0)throw new IOException("Пустая запись.");
                }
                return new WaveFormat(spec.rate,spec.channels);
            }finally{sf_close(f);}
        }
        using(var r=new MediaFoundationReader(source)){
            var fmt=r.WaveFormat;
            if(fmt.BitsPerSample!=16||fmt.Channels>2)throw new IOException("Откройте моно или стерео.");
            Space(file,r.Length);
            using(var output=File.Create(file)){byte[] buf=new byte[131072];int count;while((count=r.Read(buf,0,buf.Length))>0){Check();output.Write(buf,0,count);}if(output.Length==0)throw new IOException("Пустая запись.");}
            return fmt;
        }
    }
    static void Space(string file,long bytes){
        if(new DriveInfo(Path.GetPathRoot(file)).AvailableFreeSpace<bytes+60000000)throw new IOException("Недостаточно места для кэша.");
    }
    static string[] exts={"wav","mp3","flac","m4a","ogg","aiff"};
    string sourcePath;
    int preferred=1;
    void Encode(string path,Stream audio,int hz,int ch){
        string ext=Path.GetExtension(path).ToLowerInvariant();
        string tmp=Path.Combine(Path.GetDirectoryName(path),Guid.NewGuid().ToString("N")+ext);
        try{
            if(ext==".m4a"||ext==".mp3"){
                using(var r=new RawSourceWaveStream(audio,new WaveFormat(hz,ch)))
                using(var res=new MediaFoundationResampler(r,new WaveFormat(44100,2)))
                    if(ext==".mp3")MediaFoundationEncoder.EncodeToMp3(res,tmp,192000);else MediaFoundationEncoder.EncodeToAac(res,tmp,192000);
            }else{
                int format;
                switch(ext){
                    case ".wav":format=0x10002;break;
                    
                    case ".flac":format=0x170002;break;
                    case ".ogg":format=0x200060;break;
                    case ".aiff":format=0x20002;break;
                    default:throw new IOException("Выберите формат из списка.");
                }
                SF spec=new SF{channels=ch,rate=hz,format=format};
                IntPtr f=sf_wchar_open(tmp,32,ref spec);
                if(f==IntPtr.Zero)throw new IOException("Кодек не поддерживает эту частоту или папка недоступна. Попробуйте WAV.");
                int rc;
                try{
                    byte[] buf=new byte[65536];int n;
                    while((n=audio.Read(buf,0,buf.Length))>0){
                        int frames=n/(2*ch);
                        if(n%(2*ch)!=0||sf_writef_short(f,buf,frames)!=frames)throw new IOException("Ошибка записи.");
                    }
                }finally{rc=sf_close(f);}
                if(rc!=0)throw new IOException("Не удалось завершить запись.");
            }
            if(new FileInfo(tmp).Length<44)throw new IOException("Не удалось сохранить звук.");
            if(File.Exists(path))File.Replace(tmp,path,null);else File.Move(tmp,path);
        }finally{if(File.Exists(tmp))File.Delete(tmp);}
    }
    async void Export(){
        if(busy)return;
        try{
            double a=Time(start),b=Time(end);
            ValidateRange(a,b);
            Directory.CreateDirectory(clips);
            using(var d=new SaveFileDialog{
                Title="Сохранить фрагмент как",InitialDirectory=clips,FilterIndex=preferred,
                FileName=title+"_"+start.Text.Replace(':','-').Replace('.','-'),
                Filter="WAV • PCM 16 бит|*.wav|MP3|*.mp3|FLAC • без потерь|*.flac|M4A • AAC|*.m4a|OGG • Vorbis|*.ogg|AIFF • PCM|*.aiff",
                AddExtension=true,OverwritePrompt=true,RestoreDirectory=true}){
                if(d.ShowDialog(this)!=DialogResult.OK)return;
                string path=d.FileName;
                if(String.Equals(path,sourcePath,StringComparison.OrdinalIgnoreCase))throw new IOException("Выберите имя, отличное от исходного файла.");
                if(!String.Equals(Path.GetExtension(path),"."+exts[d.FilterIndex-1],StringComparison.OrdinalIgnoreCase))throw new IOException("Расширение файла должно соответствовать выбранному формату.");
                busy=true;again.Enabled=save.Enabled=false;info.Text="Сохраняю фрагмент…";
                int hz=rate,ch=channels;
                await Task.Run(()=>{using(var input=new Slice(data,hz,ch,a,b))Encode(path,input,hz,ch);});
                preferred=d.FilterIndex;clips=Path.GetDirectoryName(path);info.Text="Сохранено   "+path;
            }
        }catch(Exception e){info.Text="Сохранение не выполнено";MessageBox.Show(this,e.Message,"AudioBook Cutter");}
        finally{busy=false;again.Enabled=true;save.Enabled=list.SelectedIndices.Count>0;}
    }
    async void Import(){
        if(busy)return;
        using(var d=new OpenFileDialog{Filter="Аудио|*.mp3;*.wav;*.m4a;*.wma;*.flac;*.aac;*.ogg;*.opus;*.aif;*.aiff;*.au;*.caf;*.m4b;*.w64;*.mp2|Все файлы|*.*"}){
            if(d.ShowDialog()!=DialogResult.OK){if(data!=null)home.Visible=false;return;}
            string source=d.FileName;
            bool skip=manual.Checked,quick=fast.Checked;
            string language=codes[lang.SelectedIndex];
            Remember();busy=importing=true;cancelled=false;
            back.Visible=fast.Enabled=lang.Enabled=add.Enabled=manual.Enabled=again.Enabled=false;
            cancel.Visible=cancel.Enabled=true;
            string dir=Path.Combine(Root,"Cache",Guid.NewGuid().ToString("N"));
            bool fresh=true;
            try{
                var baseDir=Path.GetDirectoryName(dir);
                string identity=source+"\\n"+new FileInfo(source).Length+"-"+File.GetLastWriteTimeUtc(source).Ticks+"-";
                string wanted=skip?"True":"False"+(quick?"-fast":"-full");
                string target="book-"+(skip?"cut":language+(quick?"-fast":"-full"))+".log";
                Directory.CreateDirectory(baseDir);
                foreach(var candidate in Directory.GetDirectories(baseDir)){
                    var key=Path.Combine(candidate,"key.txt");
                    if(!File.Exists(key)||!File.Exists(Path.Combine(candidate,"info.txt")))continue;
                    var old=File.ReadAllText(key);
                    if(!old.StartsWith(identity,StringComparison.Ordinal)||!File.Exists(Path.Combine(candidate,"book.pcm")))continue;
                    dir=candidate;fresh=false;
                    if(File.Exists(Path.Combine(dir,target))){
                        if(!skip&&BrokenLog(Path.Combine(dir,target)))target=target.Replace(".log","-retry.log");
                        break;
                    }
                    if(old==identity+wanted&&(skip||language=="auto")&&!BrokenLog(Path.Combine(dir,"book.log"))){target="book.log";break;}
                }
                totalMs=doneMs=0;elapsed.Restart();RefreshProgress();pulse.Start();
                if(!File.Exists(Path.Combine(dir,target))){
                    await Task.Run(()=>Build(source,dir,skip,quick,language,target));
                    if(fresh)File.WriteAllText(Path.Combine(dir,"key.txt"),identity+"shared");
                }
                Check();search.Clear();logName=target;LoadBook(dir);sourcePath=source;home.Visible=false;
                info.Text=timed?"Обрезка по времени. Выберите минуту и уточните границы.":"Колесо — прокрутка, Ctrl + колесо — масштаб. Правый клик по строке — выбрать язык.";
                if(search.Enabled)search.Focus();
                Remember();
            }catch(Exception e){
                if(fresh&&Directory.Exists(dir)&&!File.Exists(Path.Combine(dir,"key.txt"))){
                    try{Directory.Delete(dir,true);}catch(IOException){}catch(UnauthorizedAccessException){}
                }
                if(cancelled){Status("Обработка отменена");if(data!=null)home.Visible=false;}
                else{Status("Не удалось открыть аудио.");MessageBox.Show(e.Message);}
            }
            finally{
                pulse.Stop();elapsed.Stop();busy=importing=cancelled=false;cancel.Visible=false;
                back.Visible=data!=null;lang.Enabled=fast.Enabled=!manual.Checked;add.Enabled=manual.Enabled=again.Enabled=true;
                save.Enabled=list.SelectedIndices.Count>0;if(closing)Close();
            }
        }
    }
    static int Pause(byte[] b,int bytes){
        if(bytes<=16000*2*16)return bytes;
        double best=double.MaxValue;int cut=13*32000;
        for(int p=10*32000;p<16*32000-3200;p+=640){
            double score=0;
            for(int j=p;j<p+3200;j+=8)score+=Math.Abs((int)BitConverter.ToInt16(b,j));
            score*=1+Math.Abs(p-13*32000)/180000.0;
            if(score<best){best=score;cut=p+1600;}
        }
        return cut;
    }
    List<Cue> Speech(string wav,string language,bool quick,int offset,int span){
        Check();
        bool mixed=language=="mix";
        int threads=Math.Max(1,Math.Min(8,Environment.ProcessorCount/2));
        string options=quick?"-bs 1 -bo 1 -nf":"-bs 3 -bo 3";
        var psi=new ProcessStartInfo(Path.Combine(Root,"Whisper","whisper-cli.exe"),"-m ggml-small.bin -l "+(mixed?"auto":language)+" -pp -t "+threads+" -mc 0 "+options+" -f \""+wav+"\""){
            UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=Path.Combine(Root,"Whisper"),RedirectStandardError=true,RedirectStandardOutput=true,StandardOutputEncoding=Encoding.UTF8};
        var lines=new List<Cue>();string detected="";double probability=0;
        using(var proc=Process.Start(psi)){
            try{proc.PriorityClass=ProcessPriorityClass.BelowNormal;}catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}
            active=proc;
            try{
                if(cancelled){CancelProcess(proc);Check();}
                object gate=new object();
                Action<int> advance=ms=>{lock(gate)doneMs=Math.Max(doneMs,Math.Min(totalMs-1,offset+Math.Min(span,ms)));};
                proc.ErrorDataReceived+=(sender,ev)=>{
                    if(ev.Data==null)return;
                    var m=Regex.Match(ev.Data,@"progress\s*=\s*(\d{1,3})\s*%");
                    if(m.Success)advance(span*int.Parse(m.Groups[1].Value)/100);
                    var l=Regex.Match(ev.Data,@"detected language:\s*(\w+)\s*\(p = ([0-9.]+)");
                    if(l.Success){detected=l.Groups[1].Value;double.TryParse(l.Groups[2].Value,NumberStyles.Float,CultureInfo.InvariantCulture,out probability);}
                };
                proc.BeginErrorReadLine();
                string line;while((line=proc.StandardOutput.ReadLine())!=null){
                    var match=Regex.Match(line,@"\[(\d+:\d+:\d+\.\d+) --> (\d+:\d+:\d+\.\d+)\]\s*(.+)");
                    if(!match.Success)continue;
                    double a=Parse(match.Groups[1].Value),b=Math.Min(span/1000.0,Parse(match.Groups[2].Value));
                    advance((int)(1000*b));if(b>a)lines.Add(new Cue(a+offset/1000.0,b+offset/1000.0,match.Groups[3].Value.Trim()));
                }
                proc.WaitForExit();Check();if(proc.ExitCode!=0)throw new IOException("Whisper завершился с ошибкой "+proc.ExitCode);
            }finally{active=null;if(!proc.HasExited)CancelProcess(proc);}
        }
        if(mixed&&detected!="ru"&&(detected!="ar"||probability<.81)){
            var alt=Speech(wav,"ru",false,offset,span);
            if(alt.Any(x=>Regex.IsMatch(x.Text,@"[а-яА-Я]{2,}")&&!x.Text.StartsWith("(")))return alt;
        }
        return lines;
    }
    static void CancelProcess(Process p){try{if(!p.HasExited)p.Kill();}catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}}
    void Build(string source,string dir,bool skip,bool quick=true,string language="auto",string target="book.log"){
        Directory.CreateDirectory(dir);
        string file=Path.Combine(dir,"book.pcm"),log=Path.Combine(dir,target),metaFile=Path.Combine(dir,"info.txt");
        WaveFormat fmt;
        if(File.Exists(file)&&File.Exists(metaFile)){
            var meta=File.ReadAllLines(metaFile);fmt=new WaveFormat(int.Parse(meta[1]),int.Parse(meta[2]));
        }else{
            fmt=Decode(source,file);
            File.WriteAllLines(metaFile,new[]{Path.GetFileNameWithoutExtension(source),fmt.SampleRate.ToString(),fmt.Channels.ToString()});
        }
        Check();if(skip){Atomic(log,"");return;}
        string wav=Path.Combine(dir,Guid.NewGuid().ToString("N")+".wav");
        var transcript=new StringBuilder();
        try{
            using(var input=File.OpenRead(file))
            using(var raw=new RawSourceWaveStream(input,fmt))
            using(var res=new MediaFoundationResampler(raw,new WaveFormat(16000,1))){
                totalMs=Math.Max(1,(int)Math.Round(new FileInfo(file).Length*1000.0/fmt.AverageBytesPerSecond));
                byte[] block=new byte[32000*(language=="mix"?17:300)];
                int used=0;long position=0;
                while(true){
                    Check();
                    while(used<block.Length){Check();int n=res.Read(block,used,block.Length-used);if(n==0)break;used+=n;}
                    if(used==0)break;
                    int size=language=="mix"?Pause(block,used):used;
                    int offset=(int)Math.Round(position/32.0),span=(int)Math.Round(size/32.0);
                    using(var w=new WaveFileWriter(wav,res.WaveFormat))w.Write(block,0,size);
                    var rows=Speech(wav,language,quick,offset,span);
                    if(Repeats(rows)){
                        var retry=new List<Cue>();
                        for(int pos=0;pos<size;pos+=32000*30){
                            Check();int amount=Math.Min(size-pos,32000*30);
                            using(var w=new WaveFileWriter(wav,res.WaveFormat))w.Write(block,pos,amount);
                            var slice=Speech(wav,language,false,offset+pos/32,amount/32);
                            if(Repeats(slice))retry.Add(new Cue((offset+pos/32)/1000.0,(offset+(pos+amount)/32)/1000.0,"[Проверьте речь • правый клик для выбора языка]"));
                            else retry.AddRange(slice);
                        }
                        if(retry.Count>0)rows=retry;
                    }
                    foreach(var c in rows)transcript.AppendLine("["+Clock(c.A)+" --> "+Clock(c.B)+"] "+c.Text);
                    used-=size;if(used>0)Buffer.BlockCopy(block,size,block,0,used);
                    position+=size;doneMs=Math.Min(totalMs,offset+span);
                }
            }
            Check();Atomic(log,transcript.ToString());
        }finally{if(File.Exists(wav))File.Delete(wav);}
    }
    [STAThread] static int Main(string[] args){
        Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
        try{
            using(var app=new Cutter()){
                if(args.Length>0&&args[0]=="--test"){
                    var handle=app.Handle;var listHandle=app.list.Handle;
                    if(app.data!=null||app.cues.Count!=0)throw new Exception("Startup");
                    var dir=Path.Combine(Path.GetTempPath(),"abc3-"+Guid.NewGuid());
                    app.Build(args[1],dir,true);app.LoadBook(dir);
                    Console.WriteLine(dir+" "+app.length+"s");
                    app.SelectCue(app.cues[0]);
                    var raw=app.Read(0,3);
                    foreach(var ext in exts){
                        string path=Path.Combine(dir,"Тест."+ext);
                        using(var input=new Slice(app.data,app.rate,app.channels,0,3))app.Encode(path,input,app.rate,app.channels);
                        string decoded=Path.Combine(dir,"check.pcm");
                        var fmt=app.Decode(path,decoded);
                        double t=new FileInfo(decoded).Length/(double)fmt.AverageBytesPerSecond;
                        Console.WriteLine(ext+" "+t+" "+fmt);
                        if(Math.Abs(t-3)>.15)throw new Exception("Duration");
                        if(new[]{"wav","flac","aiff"}.Contains(ext)&&!raw.SequenceEqual(File.ReadAllBytes(decoded)))throw new Exception("Mismatch");
                    }
                    app.start.Text="00:00:02.000";app.end.Text="00:00:01.000";
                    try{app.ValidateRange(Time(app.start),Time(app.end));throw new Exception("Range");}catch(ArgumentException){}
                    var sw=Stopwatch.StartNew();
                    for(int j=0;j<20;j++){app.ComputePeaks();while(app.running){Application.DoEvents();System.Threading.Thread.Yield();}Application.DoEvents();}
                    Console.WriteLine("20 peak builds ms "+sw.ElapsedMilliseconds);sw.Restart();
                    using(var bmp=new Bitmap(936,104))using(var g=Graphics.FromImage(bmp))for(int j=0;j<20;j++)app.PaintWave(null,new PaintEventArgs(g,app.wave.ClientRectangle));
                    Console.WriteLine("20 redraws ms "+sw.ElapsedMilliseconds);
                    if(args.Length>2){app.Build(args[2],dir+"-speech",false);app.LoadBook(dir+"-speech");Console.WriteLine(app.cues.Count+" cues");}
                    Console.WriteLine("OK");
                    return 0;
                }
                Application.Run(app);
            }return 0;
        }catch(Exception e){if(args.Length>0)Console.WriteLine(e);else MessageBox.Show(e.Message);return 1;}
    }
}



