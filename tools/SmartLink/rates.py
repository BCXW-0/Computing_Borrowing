"""Interpret borrower-side receipts. A listing heartbeat is never a byte counter."""
from datetime import datetime, timedelta

ROUTES={'ssh':'SSH','lan':'私网 QUIC','ipv6':'IPv6 QUIC','ice':'ICE 直连','tcp':'私网 TCP'}

def route_panel(events,now):
    """Only display bounded labels and numbers. Do not echo addresses or control frames."""
    if not events:return ''
    start=next((i for i in range(len(events)-1,-1,-1) if 'remaining_blocks' in events[i]),None)
    if start is None:return ''
    recent=events[start:]
    rates={}
    failed=set()
    active=None
    for item in recent:
        if 'measured_MiB_s' in item:
            rates=item['measured_MiB_s']
            failed.update(item.get('unavailable',[]))
        if 'fenced' in item:
            failed.update(set(rates)-{'ssh'})
            active='ssh'
        if item.get('selected') in ROUTES:active=item['selected']
    last=recent[-1]
    age=(now-datetime.fromisoformat(last['at'])).total_seconds()
    if last.get('verification')=='failed':status='当前核对失败，请检查授权、分块和回执'
    elif last.get('verification')=='checking':status='正在核对分块与回执'
    elif last.get('verification')=='inventory':status='目录已核对，内容未复核'
    elif last.get('confirmed') is True:status='本轮传输已完成'
    elif last.get('remaining_bytes')==0:status='分块已收齐，等待最终确认'
    elif not 0<=age<=120:status='等待新的分块回执'
    elif active:status='本块选用 '+ROUTES[active]
    else:status='正在核对可用线路'
    cells=[]
    for label,name in ROUTES.items():
        rate=rates.get(label)
        if label in failed:value='未启用'
        elif isinstance(rate,(int,float)) and 0<rate<100000:value=f'{rate:.2f} MiB/s'
        elif label=='ssh':value='已配对'
        else:continue
        cells.append(f'<div><small>{name}</small><strong>{value}</strong></div>')
    return ('<h2>传输策略　自动选路</h2><p>'+status+'</p><article>'+''.join(cells)+
            '</article><p>显示本轮上传测速中位数。模型以密文传输，详细记录仅保存在借用端。未启用自动端口映射。</p>')

def throughput(rows, now, hybrid, has_hold, remaining):
    public=[e for e in rows if e.get('via')=='public']
    def speed(group):
        elapsed=sum(e['seconds'] for e in group)
        return sum(e['size']-28 for e in group)/1048576/elapsed if elapsed>0 else 0.
    result=dict(label='最近分块',rate='暂无新回执',detail='',eta='',minutes=None,
                status='等待权重回执',average=speed(public))
    using_public=has_hold and bool(hybrid)
    count=hybrid.get('new',0)
    if using_public:
        group=public[-count:] if count else []
        result['label']='公开源最近一块'
    else:
        group=[]
        for row in reversed(rows):
            via=row.get('via','ssh')
            if via not in ROUTES or row.get('recovered'):
                if group:break
                continue
            if group and via!=group[-1].get('via','ssh'):break
            group.append(row)
        group.reverse()
        route=ROUTES[group[-1].get('via','ssh')] if group else 'SSH'
        result['label']=route+' 最近一块'
    if not remaining:
        result.update(status='正在核对分块清单',rate='已收齐')
        return result
    if has_hold and hybrid.get('state')=='stopped':
        result.update(status='魔搭下载已停止，等待续传',rate='已停止')
        return result
    if has_hold and (not group or hybrid.get('state')=='waiting'):
        result.update(status='等待加速通道回执')
        return result
    if not group:return result
    entry=group[-1]
    last=datetime.fromisoformat(entry['at'])
    age=max(0,int((now-last).total_seconds()))
    if age>95:
        result.update(status='超过 95 秒未收到新分块，正在等待核对',rate='暂无近期速率')
        return result
    # An SSH reconnect can deliver old events back-to-back. Compare provider
    # timestamps with relative delivery lag, independent of clock offset.
    if using_public and 'sourceTime' in entry:
        def lag(e):return datetime.fromisoformat(e['at']).timestamp()-e['sourceTime']
        if lag(entry)-min(lag(e) for e in public if 'sourceTime' in e)>95:
            result.update(status='正在补收历史回执',rate='暂无近期速率')
            return result
    recent=group[-3:]
    rate=speed([entry])
    mean=speed(recent)
    if not mean or not rate:return result
    result.update(status='提供端正在获取公开底模' if using_public else route+' 正在传输加密权重',
                  rate=f'{rate:.2f} MiB/s',
                  detail=f'最近一块耗时 {entry["seconds"]:.1f} 秒，折合 {rate*8.388608:.2f} Mbps。近 {len(recent)} 块平均 {mean:.2f} MiB/s。')
    if len(recent)>=2:
        seconds=remaining/1048576/mean+(remaining/33554432)*(.1 if using_public else .5)
        end=last+timedelta(seconds=seconds)
        if end>now:
            result.update(minutes=round((end-now).total_seconds()/60,1),
                          eta='按近期速度约 '+end.strftime('%H:%M')+' 收齐分块')
    return result
