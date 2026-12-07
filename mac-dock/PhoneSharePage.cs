using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;

namespace MacDock
{
    // The web pages the other device sees: an AirDrop-like radar with the PC as a bubble, and a share sheet
    // with the files as a list, grid or stack. Everything is inline: the page loads nothing from the internet.
    sealed partial class PhoneShareServer
    {
        const string Css = @"
:root{color-scheme:light dark;--bg:#f2f2f7;--card:#fff;--text:#000;--dim:#6c6c70;--fill:#7676801f;--ring:#007aff30;--blue:#007aff;--seg:#fff}
@media(prefers-color-scheme:dark){:root{--bg:#000;--card:#1c1c1e;--text:#fff;--dim:#98989f;--fill:#7676803d;--ring:#0a84ff40;--blue:#0a84ff;--seg:#636366}}
*{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
body{font:17px -apple-system,BlinkMacSystemFont,'Segoe UI',sans-serif;margin:0 auto;max-width:560px;min-height:100vh;background:var(--bg);color:var(--text);display:flex;flex-direction:column}
h1{font-size:22px;margin:0;text-align:center;padding-top:20px}p{margin:4px 16px;color:var(--dim);font-size:14px;text-align:center}
.radar{position:relative;height:300px;overflow:hidden;display:flex;align-items:center;justify-content:center}
.radar i{position:absolute;left:50%;top:calc(50% - 35px);border:1px solid var(--ring);border-radius:50%;width:var(--d);height:var(--d);margin:calc(var(--d)/-2) 0 0 calc(var(--d)/-2)}
.radar i.wave{--d:520px;border-width:2px;transform:scale(.2);opacity:0;animation:wave 3.6s ease-out infinite;animation-delay:var(--t)}
@keyframes wave{0%{transform:scale(.2);opacity:1}100%{transform:scale(1);opacity:0}}
.peer{position:relative;display:flex;flex-direction:column;align-items:center;cursor:pointer;max-width:90%}
.bubble{position:relative;width:104px;height:104px;border-radius:50%;background:linear-gradient(#a8adb8,#747985);display:flex;align-items:center;justify-content:center;box-shadow:0 8px 24px #0003;transition:transform .15s}
.peer:active .bubble,.over .bubble{transform:scale(1.08)}
.bubble svg{width:56px;height:56px;color:#fff}.bubble .arc{position:absolute;inset:-8px;width:120px;height:120px;transform:rotate(-90deg);color:var(--blue)}
.arc circle{fill:none;stroke:currentColor;stroke-width:4;stroke-linecap:round;stroke-dasharray:0 400;transition:stroke-dasharray .4s}
.peer b{margin-top:14px;font-size:15px;overflow-wrap:anywhere;text-align:center}.peer small{color:var(--dim);font-size:13px;text-align:center;min-height:18px;font-variant-numeric:tabular-nums}
.busy small{color:var(--blue)}
.sheet{flex:1;background:var(--card);border-radius:22px 22px 0 0;padding:8px 16px 28px;box-shadow:0 -4px 24px #0000001a}
.grab{width:36px;height:5px;border-radius:3px;background:var(--fill);margin:0 auto 10px}
h2{font-size:13px;color:var(--dim);text-transform:uppercase;margin:18px 0 8px;font-weight:600}
.seg{display:flex;background:var(--fill);border-radius:9px;padding:2px;margin:12px 0}
.seg button{flex:1;border:0;background:none;color:inherit;font:600 13px inherit;font-family:inherit;padding:7px;border-radius:7px;display:flex;gap:6px;align-items:center;justify-content:center;cursor:pointer}
.seg button.on{background:var(--seg);box-shadow:0 1px 4px #0003}.seg svg{width:15px;height:15px}
.item{display:flex;align-items:center;gap:12px;color:inherit;text-decoration:none}
.name{overflow-wrap:anywhere;flex:1;min-width:0;font-size:15px}.item small{display:block;color:var(--dim);font-size:12px}
.icon{flex:none;width:44px;height:44px;border-radius:11px;color:#fff;display:flex;align-items:center;justify-content:center;background:#8e8e93}.icon svg{width:26px;height:26px}
.photo{background:#34c759}.video{background:#af52de}.audio{background:#ff2d55}.doc{background:#007aff}.zip{background:#ff9500}
.get{flex:none;width:22px;height:22px;color:var(--blue)}
.list .item{padding:9px 0;border-bottom:1px solid var(--fill)}
.grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(96px,1fr));gap:10px}
.grid .item{flex-direction:column;text-align:center;gap:6px;padding:12px 6px;border-radius:14px;background:var(--fill);justify-content:flex-start}
.grid .icon{width:64px;height:64px;border-radius:16px}.grid .icon svg{width:36px;height:36px}.grid .name{flex:none;width:100%;font-size:13px;display:-webkit-box;-webkit-line-clamp:2;-webkit-box-orient:vertical;overflow:hidden}.grid .get{display:none}
.stack:not(.open){position:relative;height:190px;cursor:pointer}
.stack:not(.open) .item{position:absolute;left:50%;top:28px;width:96px;margin-left:-48px;pointer-events:none;transform:rotate(calc(var(--r)*1deg)) translateY(calc(var(--c)*-3px));z-index:calc(100 - var(--c))}
.stack:not(.open) .item:nth-child(n+6),.stack:not(.open) .name,.stack:not(.open) small,.stack:not(.open) .get{display:none}
.stack:not(.open) .icon{width:96px;height:112px;border-radius:16px;box-shadow:0 6px 18px #0004;border:2px solid var(--card)}.stack:not(.open) .icon svg{width:46px;height:46px}
.stack.open{padding:4px 0;overflow-x:clip}
.stack.open .item{margin:0 44px 10px 0;padding:9px 12px;border-radius:16px;background:var(--fill);transform-origin:left center;transform:translateX(calc(var(--c)*var(--c)*.45px)) rotate(calc(var(--c)*.35deg));animation:fan .35s cubic-bezier(.2,.9,.3,1.2) backwards;animation-delay:calc(var(--c)*25ms)}
@keyframes fan{from{opacity:0;transform:translateY(calc(var(--c)*-40px))}}
.pile{display:none;text-align:center;color:var(--blue);font-size:14px;border:0;background:none;width:100%;font-family:inherit;padding:8px;cursor:pointer}
.send{display:block;text-align:center;background:var(--blue);color:#fff;border-radius:14px;padding:15px;font-weight:600;cursor:pointer}
.up{margin-top:10px;font-size:14px}.up div{display:flex;gap:10px;justify-content:space-between}.up span{overflow-wrap:anywhere;min-width:0}.up em{font-style:normal;color:var(--dim);white-space:nowrap;font-variant-numeric:tabular-nums}
.bar{height:4px;border-radius:2px;background:var(--fill);margin-top:5px;overflow:hidden}.bar s{display:block;height:100%;width:0;background:var(--blue);transition:width .2s}
input[type=file]{display:none}
@media(prefers-reduced-motion:reduce){*{animation:none!important}}";

        const string Symbols = @"<svg style='display:none'><defs>
<symbol id='pc' viewBox='0 0 24 24'><path fill='currentColor' d='M5 4.5h14A1.5 1.5 0 0 1 20.500 6v10h-17V6A1.500 1.500 0 0 1 5 4.5zm.5 2V14h13V6.500zM1.500 17.5h21a2 2 0 0 1-2 2h-17a2 2 0 0 1-2-2z'/></symbol>
<symbol id='photo' viewBox='0 0 24 24'><path fill='currentColor' d='M5 4h14a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2zm0 13.500h14l-4.500-6-3.500 4.500-2.500-3zM8 7a1.700 1.700 0 1 0 0 3.400A1.700 1.700 0 0 0 8 7z'/></symbol>
<symbol id='video' viewBox='0 0 24 24'><path fill='currentColor' d='M4 6h10a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2zm13 4 5-3v10l-5-3z'/></symbol>
<symbol id='audio' viewBox='0 0 24 24'><path fill='currentColor' d='M20 3v13.500a3 3 0 1 1-2-2.800V7.400L10 9v9.500a3 3 0 1 1-2-2.800V5.400z'/></symbol>
<symbol id='doc' viewBox='0 0 24 24'><path fill='currentColor' d='M7 2h7l6 6v12a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2zm6 1.800V9h5.200zM8 12v1.600h9V12zm0 4v1.600h9V16z'/></symbol>
<symbol id='zip' viewBox='0 0 24 24'><path fill='currentColor' d='M3 4h18v4H3zm1 5.500h16V19a1.500 1.500 0 0 1-1.500 1.500h-13A1.500 1.500 0 0 1 4 19zM9 12v2h6v-2z'/></symbol>
<symbol id='file' viewBox='0 0 24 24'><path fill='currentColor' d='M7 2h7l6 6v12a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2zm6 1.800V9h5.200z'/></symbol>
<symbol id='get' viewBox='0 0 24 24'><path fill='none' stroke='currentColor' stroke-width='1.8' stroke-linecap='round' stroke-linejoin='round' d='M12 2.500a9.500 9.500 0 1 0 0 19 9.500 9.500 0 0 0 0-19zM12 7v9.500M8 13l4 4 4-4'/></symbol>
<symbol id='vlist' viewBox='0 0 16 16'><path fill='currentColor' d='M1 3h2v2H1zm4 0h10v2H5zM1 7h2v2H1zm4 0h10v2H5zm-4 4h2v2H1zm4 0h10v2H5z'/></symbol>
<symbol id='vgrid' viewBox='0 0 16 16'><path fill='currentColor' d='M1 1h6v6H1zm8 0h6v6H9zM1 9h6v6H1zm8 0h6v6H9z'/></symbol>
<symbol id='vstack' viewBox='0 0 16 16'><path fill='currentColor' d='M4 1h8v1.500H4zM3 3.500h10V5H3zM2 6h12v9H2z'/></symbol>
</defs></svg>";

        const string Script = @"
var busy=0,seen={COUNT},list=document.getElementById('files');
function view(v){if(!list)return;list.className=v;fold(v);document.querySelectorAll('.seg button').forEach(function(b){b.classList.toggle('on',b.dataset.v==v)});try{localStorage.setItem('view',v)}catch(e){}}
function fold(v){var p=document.getElementById('pile');if(!p)return;var open=list.classList.contains('open');p.style.display=v=='stack'?'block':'none';p.textContent=open?'Close stack':seen+(seen==1?' file':' files')+' · tap to open'}
function toggle(){list.classList.toggle('open');fold('stack')}
if(list){var v='list';try{v=localStorage.getItem('view')||v}catch(e){}view(v=='grid'||v=='stack'?v:'list');
document.querySelectorAll('.seg button').forEach(function(b){b.onclick=function(){view(b.dataset.v)}});
document.getElementById('pile').onclick=toggle;
list.onclick=function(e){if(list.classList.contains('stack')&&!list.classList.contains('open')){e.preventDefault();toggle()}}}
pick.onchange=function(){send(Array.from(pick.files));pick.value=''};
ondragover=function(e){e.preventDefault();peer.classList.add('over')};ondragleave=function(e){if(!e.relatedTarget)peer.classList.remove('over')};
ondrop=function(e){e.preventDefault();peer.classList.remove('over');send(Array.from(e.dataTransfer.files))};
function size(b){return b>=1073741824?(b/1073741824).toFixed(2)+' GB':b>=1048576?(b/1048576).toFixed(1)+' MB':Math.round(b/1024)+' KB'}
var queue=[],running=0;
function send(files){files.forEach(function(f){var d=document.createElement('div');d.className='up';d.innerHTML='<div><span></span><em>Waiting</em></div><div class=bar><s></s></div>';
d.querySelector('span').textContent=f.name;out.appendChild(d);queue.push([f,d]);busy++});next()}
function next(){while(running<3&&queue.length)(function(f,d){running++;var x=new XMLHttpRequest(),em=d.querySelector('em'),bar=d.querySelector('s'),from=Date.now(),last=[from,0],rate=0;
x.open('POST','u?n='+encodeURIComponent(f.name));
x.upload.onprogress=function(e){var now=Date.now(),p=Math.floor(e.loaded*100/(e.total||1));bar.style.width=p+'%';
if(now-last[0]>=500){var r=(e.loaded-last[1])*1000/(now-last[0]);rate=rate?rate*.4+r*.6:r;last=[now,e.loaded]}
em.textContent=p+'%'+(rate?' · '+size(rate)+'/s':'')};
x.onloadend=function(){var ok=x.status==200,s=(Date.now()-from)/1000;em.textContent=ok?'Sent'+(s>.5?' · '+size(f.size/s)+'/s':''):x.status==507?'PC disk full':'Failed';if(ok)bar.style.width='100%';running--;busy--;next()};
x.send(f)}).apply(null,queue.shift())}
var ring=document.querySelector('.arc circle');
function poll(){fetch('stat').then(function(r){if(!r.ok)throw 0;return r.json()}).then(function(t){
var on=t.p>=0;peer.classList.toggle('busy',on);ring.style.strokeDasharray=on?(t.p*3.58)+' 400':'0 400';ring.style.opacity=on?1:0;
what.textContent=on?t.s:(t.s.indexOf('Waiting')==0?'Tap to send files':t.s);rate.textContent=t.d;
if(!busy&&!on&&t.n!=seen)location.reload();
setTimeout(poll,on||busy?500:2000)}).catch(function(){what.textContent='Not connected to the PC';rate.textContent='';peer.classList.remove('busy');ring.style.opacity=0;setTimeout(poll,3000)})}
poll();";

        static string ScriptText(int count)
        {
            string s = Script.Replace("{COUNT}", count.ToString());
            if (!AppLanguage.IsChinese) return s;
            return s
                .Replace("'Close stack'", "'收起堆叠'")
                .Replace("' file':' files')+' · tap to open'", "' 个文件':' 个文件')+' · 点击展开'")
                .Replace("<em>Waiting</em>", "<em>等待中</em>")
                .Replace("'Sent'", "'已发送'")
                .Replace("'PC disk full'", "'电脑磁盘已满'")
                .Replace("'Failed'", "'发送失败'")
                .Replace("'Tap to send files'", "'轻点发送文件'")
                .Replace("'Not connected to the PC'", "'未连接到电脑'");
        }

        static string Shell(string body)
        {
            string lang = AppLanguage.IsChinese ? "zh-CN" : "en";
            string title = AppLanguage.IsChinese ? "MacDock 文件共享" : "MacDock File Share";
            return "<!doctype html><html lang=" + lang + "><head><meta charset=utf-8><meta name=viewport content=\"width=device-width,initial-scale=1,viewport-fit=cover\"><title>" + title + "</title><style>"
                + Css + "</style></head><body>" + body + "</body></html>";
        }

        static string Radar(string inside)
        {
            return "<div class=radar><i style='--d:170px'></i><i style='--d:270px'></i><i style='--d:380px'></i><i style='--d:500px'></i>"
                + "<i class=wave style='--t:0s'></i><i class=wave style='--t:1.2s'></i><i class=wave style='--t:2.4s'></i>" + inside + "</div>";
        }

        static string Use(string id) { return "<svg viewBox='0 0 " + (id[0] == 'v' && id != "video" ? "16 16" : "24 24") + "'><use href='#" + id + "'/></svg>"; }

        static string Bubble { get { return "<span class=bubble>" + Use("pc") + "<svg class=arc viewBox='0 0 120 120'><circle cx='60' cy='60' r='57' style='opacity:0'/></svg></span>"; } }

        static string CodePage(bool locked, bool tried)
        {
            bool zh = AppLanguage.IsChinese;
            return Shell(Symbols + "<h1>" + (zh ? "文件共享" : "File Share") + "</h1>" + Radar("<span class=peer>" + Bubble + "<b>" + WebUtility.HtmlEncode(Environment.MachineName) + "</b></span>")
                + "<div class=sheet><div class=grab></div>"
                + (locked ? "<p>" + (zh ? "错误次数过多。请在电脑上停止文件共享后重新开启。" : "Too many wrong codes. Stop File Share on the PC and open it again.") + "</p>"
                    : "<p>" + (tried ? (zh ? "验证码错误。" : "Wrong code. ") : "") + (zh ? "请输入电脑上显示的验证码。" : "Enter the code shown on the PC.") + "</p><form style='text-align:center;margin-top:14px'>"
                    + "<input name=c inputmode=numeric maxlength=6 autocomplete=off aria-label=Code style='font-size:30px;width:7em;text-align:center;letter-spacing:.2em;border:0;border-radius:12px;padding:10px;background:var(--fill);color:inherit'>"
                    + "<button class=send style='border:0;width:100%;font-size:17px;font-family:inherit;margin-top:14px'>" + (zh ? "连接" : "Connect") + "</button></form>")
                + "</div>");
        }

        static string Kind(string name)
        {
            string e = Path.GetExtension(name).ToLowerInvariant();
            Func<string, bool> any = list => e.Length > 1 && list.Split(' ').Contains(e.Substring(1));
            return any("jpg jpeg png gif webp heic heif bmp tif tiff svg") ? "photo" : any("mp4 mov mkv avi webm m4v wmv") ? "video"
                : any("mp3 m4a wav flac aac ogg opus wma") ? "audio" : any("zip rar 7z gz tar iso apk msi exe") ? "zip"
                : any("pdf doc docx txt md rtf xls xlsx csv ppt pptx pages") ? "doc" : "file";
        }

        string Page()
        {
            bool zh = AppLanguage.IsChinese;
            var list = new StringBuilder();
            int count;
            lock (gate)
            {
                count = files.Count;
                for (int i = 0; i < count; i++)
                {
                    var info = new FileInfo(files[i].Value);
                    string kind = Kind(files[i].Value);
                    int c = Math.Min(i, 12), tilt = i == 0 ? 0 : (i % 2 == 0 ? 1 : -1) * (3 + Math.Min(i, 4) * 2);
                    list.Append("<a class=item style='--c:" + c + ";--r:" + tilt + "' href=\"f/" + i + "\"><span class='icon " + kind + "'>" + Use(kind) + "</span>"
                        + "<span class=name>" + WebUtility.HtmlEncode(files[i].Key) + "<small>" + (info.Exists ? TransferMeter.Size(info.Length) : (zh ? "文件已丢失" : "Missing")) + "</small></span>"
                        + "<span class=get>" + Use("get") + "</span></a>");
                }
            }
            string pc = WebUtility.HtmlEncode(Environment.MachineName);
            return Shell(Symbols + "<h1>" + (zh ? "文件共享" : "File Share") + "</h1><p>" + (zh ? "与 " + pc + " 处于同一 Wi-Fi" : "Same Wi-Fi as " + pc) + "</p>"
                + Radar("<label class=peer id=peer for=pick>" + Bubble + "<b>" + pc + "</b><small id=what>" + (zh ? "轻点发送文件" : "Tap to send files") + "</small><small id=rate></small></label>")
                + "<div class=sheet><div class=grab></div><label class=send for=pick>" + (zh ? "选择或拖放照片和文件" : "Choose or drop photos and files") + "</label><input type=file multiple id=pick><div id=out></div>"
                + (count == 0 ? "<h2>" + (zh ? "来自此电脑" : "From this PC") + "</h2><p>" + (zh ? "暂无文件。请在电脑上添加要发送的文件。" : "No files yet. Add some on the PC.") + "</p>"
                    : "<h2>" + (zh ? "来自此电脑" : "From this PC") + "</h2><div class=seg role=group aria-label=View><button data-v=list>" + Use("vlist") + (zh ? "列表" : "List") + "</button><button data-v=grid>" + Use("vgrid")
                    + (zh ? "网格" : "Grid") + "</button><button data-v=stack>" + Use("vstack") + (zh ? "堆叠" : "Stack") + "</button></div><div id=files class=list>" + list + "</div><button class=pile id=pile></button>")
                + "</div><script>" + ScriptText(count) + "</script>");
        }
    }
}
