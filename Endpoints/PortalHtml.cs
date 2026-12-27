namespace YuSwitch.Endpoints;

internal static class PortalHtml
{
    public const string Page = """
<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>用户门户 · YuSwitch</title>
<style>
  :root{
    --bg:#0b0f14;--surface:#131922;--surface2:#19212c;--border:#263242;
    --text:#e6edf3;--muted:#8b98a8;--primary:#3b82f6;--primary-h:#2563eb;
    --ok:#22c55e;--warn:#f59e0b;--danger:#ef4444;--mono:'JetBrains Mono',ui-monospace,SFMono-Regular,Menlo,monospace;
  }
  *{box-sizing:border-box}
  body{margin:0;background:var(--bg);color:var(--text);font-family:system-ui,-apple-system,"Segoe UI",Roboto,sans-serif;line-height:1.5}
  a{color:#60a5fa;text-decoration:none} a:hover{text-decoration:underline}
  .wrap{max-width:1160px;margin:0 auto;padding:24px 18px 48px}
  .topbar{display:flex;align-items:center;justify-content:space-between;gap:12px;margin-bottom:24px;padding-bottom:14px;border-bottom:1px solid var(--border)}
  .brand{display:flex;align-items:center;gap:10px;font-weight:700;font-size:18px}
  .pill{font-size:12px;padding:3px 9px;border-radius:999px;background:var(--surface2);border:1px solid var(--border);color:var(--muted)}
  .row{display:flex;align-items:center;gap:10px;flex-wrap:wrap}
  .btn{border:1px solid var(--border);background:var(--surface2);color:var(--text);padding:7px 13px;border-radius:8px;font-size:13px;cursor:pointer}
  .btn:hover{border-color:#42556e}
  .btn-primary{background:var(--primary);border-color:var(--primary);color:#fff;font-weight:600}
  .btn-primary:hover{background:var(--primary-h)}
  .btn-danger{color:#fca5a5;border-color:#5b2329}
  .btn-sm{padding:4px 9px;font-size:12px;border-radius:6px}
  .auth-box{max-width:420px;margin:48px auto;background:var(--surface);border:1px solid var(--border);border-radius:14px;padding:26px}
  .tabs{display:flex;gap:8px;margin-bottom:18px}
  .tab{flex:1;text-align:center;padding:8px;border-radius:8px;background:var(--surface2);border:1px solid var(--border);color:var(--muted);cursor:pointer;font-size:13.5px;font-weight:600}
  .tab.active{background:var(--primary);border-color:var(--primary);color:#fff}
  label{display:block;font-size:12.5px;color:var(--muted);margin-bottom:5px}
  input,select{width:100%;padding:9px 11px;border-radius:8px;border:1px solid var(--border);background:var(--bg);color:var(--text);font-size:13.5px;margin-bottom:12px}
  input:focus,select:focus{outline:none;border-color:var(--primary)}
  .alert{padding:9px 12px;border-radius:8px;font-size:13px;margin-bottom:12px;border:1px solid var(--border)}
  .alert-err{background:#3b1619;border-color:#7f252c;color:#fca5a5}
  .alert-ok{background:#123322;border-color:#1f6841;color:#86efac}
  .stats{display:grid;grid-template-columns:repeat(auto-fit,minmax(210px,1fr));gap:12px;margin-bottom:20px}
  .stat{background:var(--surface);border:1px solid var(--border);border-radius:12px;padding:14px 16px}
  .stat-k{font-size:12px;color:var(--muted)}
  .stat-v{font-size:22px;font-weight:700;margin-top:4px;font-variant-numeric:tabular-nums}
  .stat-s{font-size:12px;color:var(--muted);margin-top:2px}
  .nav-tabs{display:flex;gap:8px;margin-bottom:16px;flex-wrap:wrap}
  .nav-tabs .btn.active{background:var(--primary);border-color:var(--primary);color:#fff}
  .card{background:var(--surface);border:1px solid var(--border);border-radius:12px;padding:16px;margin-bottom:16px}
  .card h3{margin:0 0 12px;font-size:15px}
  .plans-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(250px,1fr));gap:12px}
  .plan-card{background:var(--bg);border:1px solid var(--border);border-radius:10px;padding:14px;display:flex;flex-direction:column;justify-content:space-between;gap:10px}
  table{width:100%;border-collapse:collapse;font-size:13px}
  th,td{padding:9px 10px;border-bottom:1px solid var(--border);text-align:left;vertical-align:middle}
  th{color:var(--muted);font-weight:600;font-size:12px}
  .mono{font-family:var(--mono);font-size:12px}
  .num{text-align:right;font-variant-numeric:tabular-nums}
  .badge{display:inline-block;padding:2px 7px;border-radius:6px;font-size:11.5px;background:var(--surface2);border:1px solid var(--border);color:var(--muted)}
  .badge-ok{background:#123322;border-color:#1f6841;color:#86efac}
  .badge-err{background:#3b1619;border-color:#7f252c;color:#fca5a5}
  .hidden{display:none!important}
  pre{margin:0;padding:12px;border-radius:8px;background:var(--bg);border:1px solid var(--border);overflow:auto;font-family:var(--mono);font-size:12px;color:#cbd5e1}
  .table-wrap{overflow-x:auto}
</style>
</head>
<body>
<div class="wrap">
  <div class="topbar">
    <div class="brand">
      <span>YuSwitch</span>
      <span class="pill">用户门户</span>
      <span id="fxPill" class="pill hidden"></span>
    </div>
    <div class="row">
      <span id="userEmailPill" class="pill hidden"></span>
      <a class="btn btn-sm" href="/">管理控制台</a>
      <button id="logoutBtn" class="btn btn-sm hidden" onclick="logout()">退出登录</button>
    </div>
  </div>

  <!-- Auth View -->
  <div id="authView" class="auth-box hidden">
    <div class="tabs">
      <div id="tabLogin" class="tab active" onclick="switchAuth('login')">登录</div>
      <div id="tabReg" class="tab" onclick="switchAuth('register')">注册账号</div>
    </div>
    <div id="authMsg" class="alert hidden"></div>
    <form onsubmit="submitAuth(event)">
      <label for="email">邮箱 / 手机号 / 用户名</label>
      <input id="email" type="text" placeholder="user@example.com 或手机号" required>
      <label for="password">密码（注册需 6 位以上）</label>
      <input id="password" type="password" placeholder="••••••" required minlength="6">
      <button id="authSubmit" class="btn btn-primary" style="width:100%" type="submit">登录</button>
    </form>
  </div>

  <!-- Dashboard View -->
  <div id="appView" class="hidden">
    <div class="stats">
      <div class="stat">
        <div class="stat-k">可用余额</div>
        <div id="stBalance" class="stat-v">¥0.00</div>
        <div id="stBalanceSub" class="stat-s">$0.00 USD</div>
      </div>
      <div class="stat">
        <div class="stat-k">累计消费</div>
        <div id="stSpent" class="stat-v">¥0.00</div>
        <div id="stSpentSub" class="stat-s">$0.00 USD</div>
      </div>
      <div class="stat">
        <div class="stat-k">我的 API Keys</div>
        <div id="stKeys" class="stat-v">0</div>
        <div class="stat-s">支持 OpenAI / Anthropic / Responses</div>
      </div>
      <div class="stat">
        <div class="stat-k">有效订阅</div>
        <div id="stSubs" class="stat-v">0</div>
        <div id="stUsername" class="stat-s"></div>
      </div>
    </div>

    <div class="nav-tabs">
      <button class="btn active" data-panel="keys" onclick="showPanel('keys',this)">我的 API Keys</button>
      <button class="btn" data-panel="subs" onclick="showPanel('subs',this)">订阅套餐</button>
      <button class="btn" data-panel="models" onclick="showPanel('models',this)">模型与单价</button>
      <button class="btn" data-panel="logs" onclick="showPanel('logs',this)">调用记录</button>
      <button class="btn" data-panel="credits" onclick="showPanel('credits',this)">余额流水</button>
      <button class="btn" onclick="refreshAll()" style="margin-left:auto">刷新</button>
    </div>

    <!-- Keys -->
    <div id="panel-keys">
      <div class="card">
        <h3>创建 API Key</h3>
        <div class="row">
          <div style="flex:1;min-width:170px">
            <label>名称</label>
            <input id="newKeyName" placeholder="例如 my-claude-code" style="margin-bottom:0">
          </div>
          <div style="flex:1;min-width:170px">
            <label>允许模型（逗号分隔，* 表示全部）</label>
            <input id="newKeyModels" value="*" style="margin-bottom:0">
          </div>
          <div style="min-width:180px">
            <label>绑定分组（可选）</label>
            <select id="newKeyGroup" style="margin-bottom:0">
              <option value="">默认（按账户余额）</option>
            </select>
          </div>
          <div style="align-self:flex-end">
            <button class="btn btn-primary" onclick="createKey()">+ 生成 Key</button>
          </div>
        </div>
        <div id="keyMsg" class="alert hidden" style="margin-top:12px;margin-bottom:0"></div>
      </div>

      <div class="card table-wrap">
        <h3>已有 Key</h3>
        <table>
          <thead><tr><th>名称</th><th>API Key</th><th>分组</th><th>实时并发</th><th>额度(已用/上限)</th><th>允许模型</th><th>状态</th><th style="text-align:right">操作</th></tr></thead>
          <tbody id="keysBody"></tbody>
        </table>
      </div>

      <div class="card">
        <h3>快速接入</h3>
        <pre id="sdkSnippet"></pre>
      </div>
    </div>

    <!-- Subscriptions -->
    <div id="panel-subs" class="hidden">
      <div id="subMsg" class="alert hidden"></div>
      <div class="card table-wrap">
        <h3>我的当前订阅</h3>
        <table>
          <thead><tr><th>分组</th><th>状态</th><th>日用量 / 上限</th><th>周用量 / 上限</th><th>月用量 / 上限</th><th>到期时间</th></tr></thead>
          <tbody id="mySubsBody"></tbody>
        </table>
      </div>
      <div class="card">
        <h3>可购订阅套餐（使用账户人民币余额支付）</h3>
        <div id="plansGrid" class="plans-grid"></div>
      </div>
    </div>

    <!-- Models -->
    <div id="panel-models" class="hidden">
      <div class="card table-wrap">
        <h3>可用模型与单价（折算人民币元/1M tokens，同时显示原币种报价）</h3>
        <table>
          <thead>
            <tr>
              <th>模型名</th><th class="num">输入</th><th class="num">输出</th>
              <th class="num">缓存读</th><th class="num">缓存写</th><th class="num">推理</th>
              <th>原价币种</th><th>能力</th>
            </tr>
          </thead>
          <tbody id="modelsBody"></tbody>
        </table>
      </div>
    </div>

    <!-- Logs -->
    <div id="panel-logs" class="hidden">
      <div class="card table-wrap">
        <h3>最近调用记录</h3>
        <table>
          <thead>
            <tr>
              <th>时间</th><th>模型</th><th class="num">输入 / 输出</th><th class="num">推理 / 缓存读 / 写</th>
              <th>倍率 / 方式</th><th>状态</th><th class="num">实扣 (¥ / $)</th><th>计费状态</th>
            </tr>
          </thead>
          <tbody id="logsBody"></tbody>
        </table>
      </div>
    </div>

    <!-- Credits -->
    <div id="panel-credits" class="hidden">
      <div class="card table-wrap">
        <h3>余额变动流水</h3>
        <table>
          <thead><tr><th>时间</th><th>类型</th><th class="num">变动 (¥)</th><th>参考</th><th>备注</th></tr></thead>
          <tbody id="creditsBody"></tbody>
        </table>
      </div>
    </div>
  </div>
</div>

<script>
let authMode = 'login';
let currentUser = null;
let usdRate = 7.20;

function fmtDec(val, minDec=2, maxDec=6){
  const n = Number(val || 0);
  if (n !== 0 && Math.abs(n) < 0.0001 && maxDec < 10) maxDec = 10;
  let s = n.toFixed(maxDec).replace(/\.?0+$/, '');
  const dot = s.indexOf('.');
  if (dot < 0 && minDec > 0) s += '.' + '0'.repeat(minDec);
  else if (dot >= 0 && (s.length - dot - 1) < minDec) s += '0'.repeat(minDec - (s.length - dot - 1));
  const [ip, fp] = s.split('.');
  const g = ip.replace(/\B(?=(\d{3})+(?!\d))/g, ',');
  return fp !== undefined ? `${g}.${fp}` : g;
}
function fmtYuan(val, minDec=2, maxDec=6){ const n = Number(val||0); return (n<0?'-':'') + '¥' + fmtDec(Math.abs(n), minDec, maxDec); }
function fmtUsd(cnyVal, minDec=2, maxDec=6){ const u = Number(cnyVal||0) / (usdRate||7.2); return (u<0?'-':'') + '$' + fmtDec(Math.abs(u), minDec, maxDec); }
function fmtNum(n){ return Number(n||0).toLocaleString('en-US'); }
function fmtTokens(n){
  const v = Number(n || 0);
  const sign = v < 0 ? '-' : '';
  const abs = Math.abs(v);
  if (abs >= 1e12) return sign + fmtDec(abs / 1e12, 0, 2) + 'T';
  if (abs >= 1e9) return sign + fmtDec(abs / 1e9, 0, 2) + 'B';
  if (abs >= 1e6) return sign + fmtDec(abs / 1e6, 0, 2) + 'M';
  if (abs >= 1e3) return sign + fmtDec(abs / 1e3, 0, 2) + 'K';
  return fmtNum(v);
}
function fmtTime(iso){
  if(!iso) return '-';
  const s=String(iso).trim();
  const d=new Date(s);
  if(isNaN(d.getTime())) return s.replace('T',' ').slice(0,19);
  const pad=n=>String(n).padStart(2,'0');
  return `${d.getFullYear()}-${pad(d.getMonth()+1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`;
}
function esc(s){ return String(s??'').replace(/[&<>"']/g,m=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[m])); }
function showMsg(id,text,ok){
  const el=document.getElementById(id);
  el.className='alert '+(ok?'alert-ok':'alert-err');
  el.textContent=text;
  el.classList.remove('hidden');
}

function switchAuth(mode){
  authMode=mode;
  document.getElementById('tabLogin').classList.toggle('active',mode==='login');
  document.getElementById('tabReg').classList.toggle('active',mode==='register');
  document.getElementById('authSubmit').textContent=mode==='login'?'登录':'注册并去登录';
  document.getElementById('authMsg').classList.add('hidden');
}

async function submitAuth(e){
  e.preventDefault();
  const account=document.getElementById('email').value.trim();
  const password=document.getElementById('password').value;
  if(authMode==='register'){
    const r=await fetch('/client/auth/register',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({email:account,password})});
    const d=await r.json().catch(()=>({}));
    if(!r.ok){ showMsg('authMsg',d.error||'注册失败',false); return; }
    showMsg('authMsg','注册成功，请直接点击登录',true);
    switchAuth('login');
    return;
  }
  const r=await fetch('/client/auth/login',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({account,email:account,password})});
  if(!r.ok){ showMsg('authMsg','账号或密码错误，或账号已禁用',false); return; }
  await boot();
}

async function logout(){
  await fetch('/client/auth/logout',{method:'POST'});
  currentUser=null;
  document.getElementById('appView').classList.add('hidden');
  document.getElementById('logoutBtn').classList.add('hidden');
  document.getElementById('userEmailPill').classList.add('hidden');
  document.getElementById('fxPill').classList.add('hidden');
  document.getElementById('authView').classList.remove('hidden');
}

function showPanel(name,btn){
  for(const p of ['keys','subs','models','logs','credits'])
    document.getElementById('panel-'+p).classList.toggle('hidden',p!==name);
  document.querySelectorAll('.nav-tabs .btn[data-panel]').forEach(b=>b.classList.toggle('active',b===btn));
}

function renderTopStats(){
  if(!currentUser) return;
  usdRate = Number(currentUser.usdToCnyRate || 7.2);
  document.getElementById('stBalance').textContent = fmtYuan(currentUser.balanceCny, 2, 6);
  document.getElementById('stBalanceSub').textContent = `约 ${fmtUsd(currentUser.balanceCny, 2, 6)} USD (精度 10 位小数)`;
  document.getElementById('stSpent').textContent = fmtYuan(currentUser.totalSpentCny, 2, 6);
  document.getElementById('stSpentSub').textContent = `约 ${fmtUsd(currentUser.totalSpentCny, 2, 6)} USD`;
  document.getElementById('stUsername').textContent = `${currentUser.username||''} · ${currentUser.status||'active'}`;
  const fx = document.getElementById('fxPill');
  fx.textContent = `1 USD = ¥${usdRate}`;
  fx.classList.remove('hidden');
}

async function boot(){
  const me=await fetch('/client/auth/me');
  if(!me.ok){
    document.getElementById('authView').classList.remove('hidden');
    document.getElementById('appView').classList.add('hidden');
    return;
  }
  currentUser=await me.json();
  document.getElementById('authView').classList.add('hidden');
  document.getElementById('appView').classList.remove('hidden');
  document.getElementById('logoutBtn').classList.remove('hidden');
  const pill=document.getElementById('userEmailPill');
  pill.textContent=currentUser.email;
  pill.classList.remove('hidden');
  renderTopStats();

  const origin=location.origin;
  document.getElementById('sdkSnippet').textContent=
`# OpenAI 兼容
curl ${origin}/v1/chat/completions \\
  -H "Authorization: Bearer <你的API Key>" \\
  -H "Content-Type: application/json" \\
  -d '{"model":"GLM-5.4-Inner","messages":[{"role":"user","content":"你好"}]}'

# Anthropic 兼容 (Claude Code)
export ANTHROPIC_BASE_URL=${origin}
export ANTHROPIC_AUTH_TOKEN=<你的API Key>`;

  await refreshAll();
}

async function refreshAll(){
  const me=await fetch('/client/auth/me');
  if(me.ok){
    currentUser=await me.json();
    renderTopStats();
  }
  await Promise.all([loadKeys(),loadSubs(),loadModels(),loadLogs(),loadCredits()]);
}

async function loadKeys(){
  const r=await fetch('/client/auth/api-keys');
  if(!r.ok) return;
  const d=await r.json();
  const items=d.items||[];
  document.getElementById('stKeys').textContent=items.length;
  const tb=document.getElementById('keysBody');
  if(items.length===0){ tb.innerHTML='<tr><td colspan="8" style="text-align:center;color:var(--muted)">暂无 API Key，请在上方创建</td></tr>'; return; }
  tb.innerHTML=items.map(k=>{
    const masked=k.keyValue.length>14 ? k.keyValue.slice(0,10)+'...'+k.keyValue.slice(-4) : k.keyValue;
    const quota = k.quotaLimit > 0 ? `${fmtYuan(k.quotaUsedCny)} / ${fmtYuan(k.quotaLimitCny)}` : '不限';
    const conc = `${k.inFlight||0} / ${k.maxConcurrency>0?k.maxConcurrency:'不限'}`;
    const concBadge = (k.inFlight||0)>0 ? `<span class="badge badge-ok">${conc}</span>` : `<span class="mono" style="color:var(--muted)">${conc}</span>`;
    return `<tr>
      <td>${esc(k.name)}</td>
      <td class="mono">${esc(masked)}</td>
      <td>${k.groupName?`<span class="badge">${esc(k.groupName)}</span>`:'<span style="color:var(--muted)">默认</span>'}</td>
      <td>${concBadge}</td>
      <td class="mono">${quota}</td>
      <td class="mono">${esc(k.allowedModels)}</td>
      <td>${k.enabled?'<span class="badge badge-ok">启用</span>':'<span class="badge">停用</span>'}</td>
      <td style="text-align:right">
        <button class="btn btn-sm" onclick="copyText('${esc(k.keyValue)}')">复制</button>
        <button class="btn btn-sm" onclick="toggleKey(${k.id},${!k.enabled})">${k.enabled?'停用':'启用'}</button>
        <button class="btn btn-sm btn-danger" onclick="delKey(${k.id})">删除</button>
      </td>
    </tr>`;
  }).join('');
}

async function createKey(){
  const name=document.getElementById('newKeyName').value.trim();
  const allowedModels=document.getElementById('newKeyModels').value.trim()||'*';
  const gidRaw=document.getElementById('newKeyGroup').value;
  const groupId=gidRaw?Number(gidRaw):null;
  const r=await fetch('/client/auth/api-keys',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({name,allowedModels,groupId})});
  const d=await r.json().catch(()=>({}));
  if(!r.ok){ showMsg('keyMsg',d.error||'创建失败',false); return; }
  document.getElementById('newKeyName').value='';
  showMsg('keyMsg','已生成新 Key：'+d.keyValue+'（请妥善保存）',true);
  await loadKeys();
}

async function toggleKey(id,enabled){
  await fetch('/client/auth/api-keys/'+id,{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({enabled})});
  await loadKeys();
}

async function delKey(id){
  if(!confirm('确认删除该 API Key？')) return;
  await fetch('/client/auth/api-keys/'+id,{method:'DELETE'});
  await loadKeys();
}

async function copyText(v){
  await navigator.clipboard.writeText(v);
  showMsg('keyMsg','已复制完整 Key 到剪贴板',true);
}

async function loadSubs(){
  const r=await fetch('/client/subscriptions');
  if(!r.ok) return;
  const d=await r.json();
  const subs=d.subscriptions||[];
  const plans=d.plans||[];
  const groups=d.availableGroups||[];
  document.getElementById('stSubs').textContent=subs.filter(s=>s.effectiveStatus==='active').length;

  const sel=document.getElementById('newKeyGroup');
  const prev=sel.value;
  sel.innerHTML='<option value="">默认（按账户余额）</option>'+groups.map(g=>`<option value="${g.id}">${esc(g.name)} (${g.subscriptionType==='subscription'?'订阅':'按量'} · ${g.rateMultiplier}x)</option>`).join('');
  if(prev) sel.value=prev;

  const stb=document.getElementById('mySubsBody');
  if(subs.length===0){
    stb.innerHTML='<tr><td colspan="6" style="text-align:center;color:var(--muted)">暂未开通任何订阅</td></tr>';
  }else{
    const fmtWin=(u,lim)=> `${fmtYuan(u)} / ${lim!=null?fmtYuan(lim):'不限'}`;
    stb.innerHTML=subs.map(s=>`<tr>
      <td>${esc(s.groupName)}</td>
      <td>${s.effectiveStatus==='active'?'<span class="badge badge-ok">生效中</span>':`<span class="badge badge-err">${esc(s.effectiveStatus)}</span>`}</td>
      <td class="mono">${fmtWin(s.dailyUsageCny,s.dailyLimitCny)}</td>
      <td class="mono">${fmtWin(s.weeklyUsageCny,s.weeklyLimitCny)}</td>
      <td class="mono">${fmtWin(s.monthlyUsageCny,s.monthlyLimitCny)}</td>
      <td class="mono">${esc(fmtTime(s.expiresAt))}</td>
    </tr>`).join('');
  }

  const pg=document.getElementById('plansGrid');
  if(plans.length===0){
    pg.innerHTML='<div style="color:var(--muted)">暂无在售订阅套餐</div>';
  }else{
    pg.innerHTML=plans.map(p=>{
      const lims=[
        p.dailyLimitCny!=null?`日限 ${fmtYuan(p.dailyLimitCny)}`:'',
        p.weeklyLimitCny!=null?`周限 ${fmtYuan(p.weeklyLimitCny)}`:'',
        p.monthlyLimitCny!=null?`月限 ${fmtYuan(p.monthlyLimitCny)}`:''
      ].filter(Boolean).join(' · ')||'无限额';
      return `<div class="plan-card">
        <div>
          <div style="font-weight:700;font-size:15px">${esc(p.name)}</div>
          <div style="font-size:12px;color:var(--muted);margin:4px 0">${esc(p.groupName)} · ${p.validityDays} 天 · 倍率 ${p.rateMultiplier}x</div>
          <div style="font-size:12px;color:var(--muted)">${esc(lims)}</div>
          ${p.description?`<div style="font-size:12.5px;margin-top:6px">${esc(p.description)}</div>`:''}
        </div>
        <div class="row" style="justify-content:space-between;margin-top:8px">
          <div><strong style="font-size:18px">${fmtYuan(p.priceCny)}</strong> <small style="color:var(--muted)">(约 ${fmtUsd(p.priceCny)} USD)</small></div>
          <button class="btn btn-primary btn-sm" onclick="buyPlan(${p.id},'${esc(p.name)}')">购买/续期</button>
        </div>
      </div>`;
    }).join('');
  }
}

async function buyPlan(planId,name){
  if(!confirm(`确认使用余额购买/续期「${name}」？`)) return;
  const r=await fetch('/client/subscriptions/purchase',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({planId})});
  const d=await r.json().catch(()=>({}));
  if(!r.ok){ showMsg('subMsg',d.error||'购买失败',false); return; }
  showMsg('subMsg',`购买/续期「${name}」成功！`,true);
  await refreshAll();
}

async function loadModels(){
  const r=await fetch('/client/models');
  if(!r.ok) return;
  const d=await r.json();
  usdRate=Number(d.usdToCnyRate||usdRate);
  const items=d.data||[];
  const tb=document.getElementById('modelsBody');
  if(items.length===0){ tb.innerHTML='<tr><td colspan="8" style="text-align:center;color:var(--muted)">暂无可用模型</td></tr>'; return; }
  const cell=(cny,orig,curr)=>`<div class="mono">${fmtYuan(cny,2,4)}</div><small style="color:var(--muted)">${curr==='USD'?'$'+fmtDec(orig,0,6):'¥'+fmtDec(orig,0,6)}</small>`;
  tb.innerHTML=items.map(m=>{
    const caps=[m.vision?'视觉':'',m.tools?'工具':'',m.reasoning?'推理':'',m.embeddings?'向量':'',m.rerank?'重排':'',m.imageGen?'生图':'',m.audio?'语音':''].filter(Boolean).map(x=>`<span class="badge">${x}</span>`).join(' ');
    return `<tr>
      <td class="mono">${esc(m.id)}${m.longContextThreshold>0?`<small style="display:block;color:var(--muted)">长文本>${fmtNum(m.longContextThreshold)}</small>`:''}</td>
      <td class="num">${cell(m.inputCnyPer1M,m.inputPricePer1M,m.currency)}</td>
      <td class="num">${cell(m.outputCnyPer1M,m.outputPricePer1M,m.currency)}</td>
      <td class="num">${cell(m.cacheReadCnyPer1M,m.cacheReadPricePer1M,m.currency)}</td>
      <td class="num">${cell(m.cacheCreationCnyPer1M,m.cacheCreationPricePer1M,m.currency)}</td>
      <td class="num">${cell(m.reasoningCnyPer1M,m.reasoningPricePer1M,m.currency)}</td>
      <td><span class="badge">${esc(m.currency||'USD')}</span></td>
      <td>${caps||'-'}</td>
    </tr>`;
  }).join('');
}

async function loadLogs(){
  const r=await fetch('/client/usage-logs?limit=50&offset=0');
  if(!r.ok) return;
  const d=await r.json();
  const items=d.items||[];
  const tb=document.getElementById('logsBody');
  if(items.length===0){ tb.innerHTML='<tr><td colspan="8" style="text-align:center;color:var(--muted)">暂无调用记录</td></tr>'; return; }
  tb.innerHTML=items.map(l=>`<tr>
    <td class="mono">${esc(fmtTime(l.timestamp))}</td>
    <td class="mono">${esc(l.model)}${l.longContextApplied?' <span class="badge">长文本</span>':''}</td>
    <td class="num mono" title="精确值：${fmtNum(l.promptTokens)} / ${fmtNum(l.completionTokens)}">${fmtTokens(l.promptTokens)} / ${fmtTokens(l.completionTokens)}</td>
    <td class="num mono" title="精确值：${fmtNum(l.reasoningTokens)} / ${fmtNum(l.cacheReadTokens)} / ${fmtNum(l.cacheCreationTokens)}">${fmtTokens(l.reasoningTokens)} / ${fmtTokens(l.cacheReadTokens)} / ${fmtTokens(l.cacheCreationTokens)}</td>
    <td class="mono">${esc(l.rateMultiplier??1)}x · ${l.billingType==='subscription'?'订阅':'余额'}${l.groupName?' ('+esc(l.groupName)+')':''}</td>
    <td>${l.success?'<span class="badge badge-ok">200</span>':`<span class="badge badge-err">${esc(l.statusCode)}</span>`}</td>
    <td class="num mono"><div>${fmtYuan(l.costCny,2,8)}</div><small style="color:var(--muted)">${fmtUsd(l.costCny,2,8)}</small></td>
    <td><span class="badge">${esc(l.billingStatus)}</span></td>
  </tr>`).join('');
}

async function loadCredits(){
  const r=await fetch('/client/auth/credits');
  if(!r.ok) return;
  const d=await r.json();
  const items=d.entries||[];
  const tb=document.getElementById('creditsBody');
  if(items.length===0){ tb.innerHTML='<tr><td colspan="5" style="text-align:center;color:var(--muted)">暂无流水</td></tr>'; return; }
  tb.innerHTML=items.map(e=>`<tr>
    <td class="mono">${esc(fmtTime(e.createdAt))}</td>
    <td><span class="badge">${esc(e.kind)}</span></td>
    <td class="num mono" style="color:${e.amountCents>0?'#86efac':e.amountCents<0?'#fca5a5':'var(--muted)'}">${e.amountCents>0?'+':''}${fmtYuan(e.amountCny,2,8)}</td>
    <td class="mono">${esc(e.reference)}</td>
    <td>${esc(e.note)}</td>
  </tr>`).join('');
}

boot();
</script>
</body>
</html>
""";
}
