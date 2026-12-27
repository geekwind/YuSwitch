import React, { useCallback, useEffect, useRef, useState } from 'react'
import { createRoot } from 'react-dom/client'
import { Alert, App, Button, Card, ConfigProvider, Form, Input, Select, Space, Spin,
  Statistic, Table, Tabs, Tag, Typography, theme } from 'antd'
import zhCN from 'antd/locale/zh_CN'
import './public.css'

const root = document.getElementById('public-root')
const hasAccount = !!root.querySelector('[name="account"]')
const hasToken = !!root.querySelector('[name="token"]')
const loginError = root.querySelector('.err')?.textContent
const admin = root.dataset.page === 'admin'
const brand = root.dataset.name || 'YuSwitch'
const money = (v, unit = '¥') => unit + Number(v ?? 0).toLocaleString('zh-CN', { minimumFractionDigits: 2, maximumFractionDigits: 10 })
const date = v => v ? new Date(v).toLocaleString('zh-CN', { hour12: false }) : '—'
const col = (title, dataIndex, render) => ({title, dataIndex, render, key: dataIndex || title})
const tag = (text, color) => <Tag color={color}>{text}</Tag>
const rate = v => v == null ? '不限' : money(v)

async function request(path, method = 'GET', body) {
  const res = await fetch('/client/' + path, {
    method, credentials: 'same-origin', cache: 'no-store',
    ...(body ? { headers: {'Content-Type':'application/json'}, body:JSON.stringify(body) } : {})
  })
  const data = await res.json().catch(() => null)
  if (!res.ok) {
    const fallback = res.status === 401 ? '登录已失效，请重新登录' : '操作失败，HTTP ' + res.status
    const err = new Error(typeof data?.error === 'string' ? data.error : fallback)
    err.status = res.status
    throw err
  }
  if (method==='GET' && !data) throw new Error('服务返回了无效数据，请重试')
  return data
}

function AuthFrame({title, children, link, href}) {
  return <div className="auth-wrap"><Card className="auth-card">
    <div className="brand"><span className="monogram">禹</span>{brand}</div>
    <Typography.Title level={3}>{title}</Typography.Title>
    {children}
    <div className="auth-footer"><a href={href}>{link} ↗</a></div>
  </Card></div>
}

function AdminLogin() {
  const options = []
  if (hasAccount) options.push({key:'account',label:'账号密码',children:
    <form method="post" action="/admin/login">
      <label htmlFor="acc">管理员账号</label>
      <Input id="acc" name="account" placeholder="用户名或邮箱" autoComplete="username" required autoFocus/>
      <label htmlFor="pwd">登录密码</label>
      <Input.Password id="pwd" name="password" placeholder="输入密码" autoComplete="current-password" required/>
      <Button type="primary" block htmlType="submit">账号密码登录</Button>
    </form>})
  if (hasToken) options.push({key:'token',label:'管理令牌',children:
    <form method="post" action="/admin/login">
      <label htmlFor="tok">管理员令牌</label>
      <Input.Password id="tok" name="token" placeholder="输入管理令牌" autoComplete="off" required/>
      <Button type="primary" block htmlType="submit">令牌登录</Button>
    </form>})
  return <AuthFrame title="管理员登录" link="前往用户自助门户" href="/portal">
    {loginError && <Alert type="error" showIcon message={loginError}/>}
    {options.length > 1 ? <Tabs items={options}/> : options[0]?.children}
    {!options.length && <Alert type="warning" message="请先在本机配置管理员账号或令牌。"/>}
  </AuthFrame>
}

function Login({onLogin}) {
  const [mode,setMode] = useState('login')
  const [busy,setBusy] = useState(false)
  const [error,setError] = useState('')
  const signup = mode === 'register'
  async function submit({account,password}) {
    if (busy) return
    setBusy(true)
    setError('')
    account = account.trim()
    try {
      if (signup) await request('auth/register','POST',{email:account,password})
      await request('auth/login','POST',{account,email:account,password})
      await onLogin()
    } catch (e) {
      setError(e.status === 401 ? '账号或密码错误，或账号已停用' : e.message)
    } finally {setBusy(false)}
  }
  return <AuthFrame title="用户自助门户" href="/admin/login" link="管理员登录">
    <Tabs activeKey={mode} onChange={value => {setMode(value);setError('')}} items={[
      {key:'login',label:'登录'}, {key:'register',label:'注册账号'}]}/>
    {error && <Alert type="error" showIcon message={error}/>}
    <Form layout="vertical" onFinish={submit} requiredMark={false}>
      <Form.Item name="account" label={signup?'邮箱':'登录账号'} rules={[{required:true,whitespace:true,message:'请输入账号'},
          ...(signup ? [{type:'email',message:'请输入有效邮箱'}] : [])]}>
        <Input placeholder={signup?'user@example.com':'邮箱、用户名或手机号'} autoComplete="username"/>
      </Form.Item>
      <Form.Item name="password" label="密码" rules={[{required:true,min:6,message:'密码至少需要 6 位'}]}>
        <Input.Password placeholder="输入密码" autoComplete={signup?'new-password':'current-password'}/>
      </Form.Item>
      <Button loading={busy} type="primary" block htmlType="submit">{signup?'注册并登录':'登录'}</Button>
    </Form>
  </AuthFrame>
}

function Grid({rows,columns,empty,pagination}) {
  return <Table size="middle" dataSource={rows} columns={columns} scroll={{x:'max-content'}}
    rowKey="_key" locale={{emptyText:empty}} pagination={{pageSize:10,hideOnSinglePage:true,showSizeChanger:false,...pagination}}/>
}
const indexed = list => (list || []).map((item,i) => ({...item,_key:item.id ?? i}))

function HistoryGrid({path,field,expired,...props}) {
  const [page,setPage]=useState(1)
  const [result,setResult]=useState(null)
  const [attempt,retry]=useState(0)
  useEffect(()=>{
    let active=true
    request(path+'?limit=10&offset='+(page-1)*10).then(data=>{
      if (!active) return
      if (!Array.isArray(data[field]) || !Number.isInteger(data.total))
        throw new Error('记录格式异常')
      const last=Math.max(1,Math.ceil(data.total/10))
      if (page>last) setPage(last)
      else setResult({rows:indexed(data[field]),total:data.total})
    }).catch(e=>{
      if (!active) return
      if (e.status===401) expired()
      else setResult({error:'加载失败。'+e.message})
    })
    return ()=>{active=false}
  },[path,field,page,attempt,expired])
  if (!result) return <Spin aria-label="加载中"/>
  if (result.error) return <Alert showIcon type="error" message={result.error}
    action={<Button onClick={()=>{setResult(null);retry(n=>n+1)}}>重试</Button>}/>
  return <Grid {...props} rows={result.rows} pagination={{current:page,total:result.total,
    responsive:true,showLessItems:true,showTotal:n=>'共 '+n+' 条',onChange:n=>{if(n!==page){setResult(null);setPage(n)}}}}/>
}

function Keys({data,act,busy}) {
  const [form] = Form.useForm()
  const { modal,message } = App.useApp()
  const options = data.subs.availableGroups.map(g => ({value:g.id,
    label:g.name + ' · ' + (g.subscriptionType==='subscription'?'订阅':'按量') + ' · ' + g.rateMultiplier + '×'}))
  async function copy(key) {
    try {await navigator.clipboard.writeText(key);message.success('已复制 API Key')}
    catch {message.error('复制失败，请检查浏览器剪贴板权限')}
  }
  async function create(body) {
    if (await act('auth/api-keys','POST',body,'已生成 API Key')) form.resetFields()
  }
  function remove(k) {
    message.destroy()
    modal.confirm({centered:true,title:'删除 API Key',content:'确定删除「'+k.name+'」？使用该密钥的应用将无法访问网关。',
      okText:'删除',okButtonProps:{danger:true},onOk:()=>act('auth/api-keys/'+k.id,'DELETE',null,'密钥已删除')})
  }
  const columns = [
    col('名称','name'),col('密钥','keyValue',v=><code>{v?.length>10?v.slice(0,5)+'••••'+v.slice(-4):'••••'}</code>),
    col('分组','groupName',v=>v||'默认'),col('允许模型','allowedModels'),
    col('已用 / 额度',null,(_,k)=>k.quotaLimit>0?money(k.quotaUsedCny)+' / '+money(k.quotaLimitCny):'不限'),
    col('并发',null,(_,k)=>(k.inFlight||0)+' / '+(k.maxConcurrency||'不限')),
    col('状态','enabled',v=>v?tag('启用','green'):tag('停用')),
    col('操作',null,(_,k)=><Space size="small">
      <Button size="small" onClick={()=>copy(k.keyValue)}>复制</Button>
      <Button size="small" disabled={busy} onClick={()=>act('auth/api-keys/'+k.id,'PUT',{enabled:!k.enabled},'状态已更新')}>{k.enabled?'停用':'启用'}</Button>
      <Button size="small" disabled={busy} danger onClick={()=>remove(k)}>删除</Button>
    </Space>)
  ]
  return <>
    <Form form={form} className="key-form" layout="vertical" initialValues={{allowedModels:'*'}} onFinish={create}>
      <Form.Item name="name" label="密钥名称" rules={[{required:true,whitespace:true,message:'请输入名称'}]}><Input maxLength={128} placeholder="例如 开发环境"/></Form.Item>
      <Form.Item name="allowedModels" label="允许模型"><Input placeholder="* 表示全部，多个模型用逗号分隔"/></Form.Item>
      <Form.Item name="groupId" label="计费分组"><Select options={options} allowClear placeholder="默认（账户余额）"/></Form.Item>
      <Form.Item><Button type="primary" htmlType="submit" loading={busy}>生成 Key</Button></Form.Item>
    </Form>
    <Grid rows={indexed(data.keys.items)} columns={columns} empty="尚未生成 API Key"/>
    <Typography.Title level={5}>客户端接入示例</Typography.Title>
    <Typography.Paragraph copyable className="snippet">{'curl '+location.origin+'/v1/chat/completions -H "Authorization: Bearer <你的API Key>" -H "Content-Type: application/json" -d \'{"model":"<模型名>","messages":[{"role":"user","content":"你好"}]}\''}</Typography.Paragraph>
    <Typography.Paragraph copyable className="snippet">{'export ANTHROPIC_BASE_URL='+location.origin+'\nexport ANTHROPIC_AUTH_TOKEN=<你的API Key>'}</Typography.Paragraph>
  </>
}

function Plans({data,act,busy}) {
  const {modal,message}=App.useApp()
  const confirming=useRef(false)
  const limit = (title,prefix) => col(title,null,(_,s)=>money(s[prefix+'UsageCny'])+' / '+rate(s[prefix+'LimitCny']))
  const columns = [col('分组','groupName'),col('状态','effectiveStatus',v=>v==='active'?tag('生效中','green'):tag(v,'orange')),
    limit('每日用量 / 限额','daily'),limit('每周用量 / 限额','weekly'),limit('每月用量 / 限额','monthly'),col('到期时间','expiresAt',date)]
  function purchase(p) {
    if (busy || confirming.current) return
    confirming.current=true
    message.destroy()
    modal.confirm({centered:true,title:'购买或续期',content:'将从余额扣除 '+money(p.priceCny)+'，购买「'+p.name+'」'+p.validityDays+' 天。',okText:'确认购买',
      afterClose:()=>{confirming.current=false},
      onOk:()=>act('subscriptions/purchase','POST',
        {planId:p.id,operationId:p.purchaseId,planVersion:p.planVersion},'购买成功')})
  }
  return <>
    <Grid columns={columns} rows={indexed(data.subs.subscriptions)} empty="暂无订阅"/>
    <Typography.Title level={5}>可选套餐</Typography.Title>
    {!data.subs.plans.length && <Alert message="暂无在售套餐" showIcon/>}
    <div className="plans">{data.subs.plans.map(p=><Card key={p.id} size="small" title={p.name}>
      <p>{p.groupName} · {p.validityDays} 天 · {p.rateMultiplier}×</p>
      {p.description && <p>{p.description}</p>}
      <p>日限 {rate(p.dailyLimitCny)} · 周限 {rate(p.weeklyLimitCny)} · 月限 {rate(p.monthlyLimitCny)}</p>
      <p><b>{money(p.priceCny)}</b> 约 {money(p.priceUsd,'$')}</p>
      <Button disabled={busy} type="primary" onClick={()=>purchase(p)}>购买/续期</Button>
    </Card>)}</div>
  </>
}


function Models({models}) {
  const price = (field,title) => col(title,field+'CnyPer1M',(v,m)=><>{money(v)}<br/>
    <Typography.Text type="secondary">{money(m[field+'PricePer1M'],m.currency==='USD'?'$':'¥')}</Typography.Text></>)
  const capabilities = {vision:'视觉',tools:'工具',reasoning:'推理',embeddings:'向量',rerank:'重排',imageGen:'生图',audio:'语音'}
  return <>
    <Typography.Paragraph type="secondary">每百万 Token 的价格，按人民币和原币种显示。</Typography.Paragraph>
    <Grid rows={indexed(models.data)} empty="暂无可用模型" columns={[
      col('模型','id',(v,m)=><>{v}{m.longContextThreshold>0 && <div>长文本 &gt; {m.longContextThreshold}</div>}</>),
      price('input','输入'),price('output','输出'),price('cacheRead','缓存读取'),price('cacheCreation','缓存写入'),price('reasoning','推理'),
      col('币种','currency'),col('能力',null,(_,m)=>Object.entries(capabilities).filter(([k])=>m[k]).map(([k,v])=><Tag key={k}>{v}</Tag>))
    ]}/>
  </>
}

function Portal() {
  const {message}=App.useApp()
  const [data,setData]=useState(null)
  const [pending,setPending]=useState(root.dataset.session==='yes')
  const [busy,setBusy]=useState(false)
  const [error,setError]=useState('')
  const [tab,setTab]=useState('keys')
  const generation=useRef(0)
  const expired=useCallback(()=>{
    ++generation.current
    setData(null)
    setPending(false)
    setError('')
    setTab('keys')
  },[])
  async function refresh() {
    const version=++generation.current
    setPending(true)
    setError('')
    try {
      const me=await request('auth/me')
      const [keys,subs,models]=await Promise.all([
        request('auth/api-keys'),request('subscriptions'),request('models')])
      if (![keys.items,subs.availableGroups,subs.subscriptions,subs.plans,models.data].every(Array.isArray))
        throw new Error('账户数据格式异常')
      if (version===generation.current) setData({me,keys,subs,models,version})
    } catch(e) {
      if (version!==generation.current) return
      if (e.status===401) expired()
      else setError('加载失败。'+e.message)
    } finally {if(version===generation.current) setPending(false)}
  }
  useEffect(()=>{if(pending) refresh()},[])
  const submitting=useRef(false)
  async function act(path,method,body,success) {
    if (submitting.current || busy || pending) return false
    submitting.current=true
    setBusy(true)
    try {
      await request(path,method,body)
      message.success(success)
      if (path==='auth/logout') expired()
      else await refresh()
      return true
    } catch(e) {
      if (e.status===401) expired()
      message.error(e.message)
      return false
    } finally {submitting.current=false;setBusy(false)}
  }
  const notice=error?<Alert message={error} type="error" showIcon action={<Button disabled={busy||pending} onClick={refresh}>重新加载</Button>}/>:null
  if (!data) return pending?<div className="auth-wrap"><Spin size="large"/></div>:notice||<Login onLogin={refresh}/>
  const {me,keys,subs,models,version}=data
  const fx=me.usdToCnyRate||7.2
  const panels=[
    {key:'keys',label:'我的 API Keys',children:<Keys data={data} act={act} busy={busy||pending}/>},
    {key:'subs',label:'订阅套餐',children:<Plans data={data} act={act} busy={busy||pending}/>},
    {key:'models',label:'模型与单价',children:<Models models={models}/>},
    {key:'logs',label:'调用记录',children:<HistoryGrid key={version} path="usage-logs" field="items" expired={expired} empty="暂无调用记录" columns={[
      col('时间','timestamp',date),col('模型','model',(v,l)=><>{v} {l.longContextApplied && tag('长文本')}</>),
      col('输入 / 输出',null,(_,l)=>[l.promptTokens,l.completionTokens].join(' / ')),
      col('推理 / 缓存读 / 缓存写',null,(_,l)=>[l.reasoningTokens,l.cacheReadTokens,l.cacheCreationTokens].join(' / ')),
      col('计费方式','billingType',(v,l)=>(l.rateMultiplier??1)+'× · '+(v==='subscription'?'订阅':'余额')+' '+(l.groupName||'')),
      col('状态','statusCode',(v,l)=>tag(v||(l.success?'成功':'失败'),l.success?'green':'red')),
      col('费用','costCny',v=><>{money(v)}<br/>{money(v/fx,'$')}</>),col('计费状态','billingStatus')
    ]}/>},
    {key:'credits',label:'余额流水',children:<HistoryGrid key={version} path="auth/credits" field="entries" expired={expired} empty="暂无流水" columns={[
      col('时间','createdAt',date), col('类型','kind',v=>tag(v)),col('变动','amountCny',v=><Typography.Text type={v<0?'danger':'success'}>{v>0?'+':''}{money(v)}</Typography.Text>),
      col('参考','reference'),col('备注','note')
    ]}/>}
  ]
  return <div className="portal">
    <header><div className="brand"><span className="monogram">禹</span>{brand} · 用户门户</div>
      <Space wrap><span>{me.email}</span><Button onClick={()=>act('auth/logout','POST',null,'已退出登录')} disabled={pending||busy}>退出登录</Button></Space>
    </header>
    {notice}
    <div className="metrics">
      <Card><Statistic title="可用余额" value={money(me.balanceCny)}/>约 {money(me.balanceCny/fx,'$')} USD</Card>
      <Card><Statistic title="累计消费" value={money(me.totalSpentCny)}/>约 {money(me.totalSpentCny/fx,'$')} USD</Card>
      <Card><Statistic title="已启用密钥" value={keys.items.filter(k=>k.enabled).length}/>共 {keys.items.length} 个 API Key</Card>
      <Card><Statistic title="有效订阅" value={subs.subscriptions.filter(s=>s.effectiveStatus==='active').length}/>1 USD = ¥{fx}</Card>
    </div>
    <Card><Tabs activeKey={tab} onChange={setTab} items={panels}
      tabBarExtraContent={<Button loading={pending} disabled={busy} onClick={refresh}>刷新</Button>}/></Card>
  </div>
}

let dark = false
try { dark = localStorage.getItem('eg-theme') === 'dark' } catch {}
document.documentElement.dataset.theme=dark?'dark':'light'
createRoot(root).render(<ConfigProvider locale={zhCN} theme={{
  algorithm:dark?theme.darkAlgorithm:theme.defaultAlgorithm,
  token:{colorPrimary:'#2563eb',borderRadius:7,controlHeight:36,fontFamily:'system-ui, "Microsoft YaHei", sans-serif'}
}}><App message={{maxCount:1}}>{admin?<AdminLogin/>:<Portal/>}</App></ConfigProvider>)
