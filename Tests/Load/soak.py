"""Closed-loop load test. All traffic and test data stay in a fresh local sandbox."""

import argparse
import asyncio
import collections
import json
import os
import secrets
import shutil
import socket
import sqlite3
import subprocess
import tempfile
import time
from pathlib import Path

import aiohttp
import psutil
from aiohttp import web

BALANCE = 10**17
ACCOUNTS = 8
# 100 input tokens at 8 USD/M and 40 output tokens at 24 USD/M, FX 7.20.
COST = 126_720_000


def free_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def seed(db, port, keys):
    # Set up data only in the empty database created by this test's first launch.
    with sqlite3.connect(db) as conn:
        assert not conn.execute("SELECT 1 FROM ApiKeys").fetchone()
        # The first boot adds a zero-value admin signup ledger row.
        conn.execute(
            "DELETE FROM CreditLedger WHERE UserId=1 AND Kind='signup' AND AmountCents=0"
        )
        assert not conn.execute("SELECT 1 FROM CreditLedger").fetchone()

        def add(table, **values):
            # Required fields with no SQLite default (fresh EF schema).
            fields = {}
            for _, col, kind, required, default, primary in conn.execute(
                f"PRAGMA table_info({table})"
            ):
                if required and not primary and default is None:
                    fields[col] = "" if kind == "TEXT" else 0
                    if "PricePer" in col:
                        fields[col] = "0"
                    if col in ("CreatedAt", "UpdatedAt"):
                        fields[col] = "2026-01-01 00:00:00"
            fields.update(values)
            conn.execute(
                f"INSERT INTO {table}({','.join(fields)}) VALUES({','.join('?' for _ in fields)})",
                list(fields.values()),
            )

        add(
            "Services",
            Id=1,
            Name="test",
            ProviderType="openai",
            Enabled=1,
            Weight=1,
            ServerUrl=f"http://127.0.0.1:{port}/v1",
            CostMultiplier="0.75",
            CredentialsJson='{"api_key":"synthetic"}',
            LimitJson="{}",
            ModelRedirectJson="{}",
            ModelMapJson="{}",
            WebSearchJson="{}",
        )
        add(
            "Models",
            ServiceId=1,
            ModelName="qa-chat",
            Aliases="qa-alias",
            Enabled=1,
            Currency="USD",
            InputPricePer1M="8",
            OutputPricePer1M="24",
            LongContextInputMultiplier="1",
            LongContextOutputMultiplier="1",
        )
        for uid, key in keys.items():
            add(
                "Users",
                Id=uid,
                Email=f"user{uid}@example.invalid",
                Username=f"test{uid}",
                Balance=BALANCE,
                Enabled=1,
                Status="active",
                Role="user",
                PasswordHash="disabled",
            )
            add(
                "ApiKeys",
                Id=uid,
                KeyValue=key,
                Name=f"test{uid}",
                UserId=uid,
                Enabled=1,
                AllowedModels="*",
                QuotaLimit=BALANCE,
                RateLimit5h=BALANCE,
                RateLimit1d=BALANCE,
                RateLimit7d=BALANCE,
            )


def reconcile(db, total, keys, copies):
    conn = sqlite3.connect(db)

    def one(query, *args):
        return conn.execute(query, args).fetchone()[0]

    # Byte arrays keep the independent oracle small even for millions of requests.
    logged = bytearray(total + 1)
    expected = collections.Counter()
    bad = collections.Counter()
    for (
        request,
        uid,
        kid,
        billing,
        fee,
        ok,
        status,
        prompt,
        output,
        stream,
    ) in conn.execute(
        "SELECT RequestId,UserId,ApiKeyId,IdempotencyKey,Cost,Success,BillingStatus,PromptTokens,CompletionTokens,Stream FROM UsageLogs"
    ):
        idx = int(request.removeprefix("case"))
        if not 1 <= idx <= total or logged[idx]:
            bad["duplicate_or_unknown"] += 1
            continue
        logged[idx] = 1
        if (
            uid != 100 + idx % ACCOUNTS
            or uid != kid
            or ((copies > 1 or idx % 3) and billing != f"idem{idx}")
        ):
            bad["identity"] += 1
        if (fee, ok, status, prompt, output, stream) != (
            COST,
            1,
            "charged",
            100,
            40,
            idx % 5 == 0,
        ):
            bad["details"] += 1
        expected[uid] += COST
    bad["missing"] = logged.count(0) - 1
    for uid in keys:
        spent = expected[uid]
        if conn.execute(
            "SELECT Balance,TotalSpent FROM Users WHERE Id=?", (uid,)
        ).fetchone() != (BALANCE - spent, spent):
            bad["account"] += 1
        if (
            conn.execute(
                "SELECT QuotaUsed,Usage5h,Usage1d,Usage7d FROM ApiKeys WHERE Id=?",
                (uid,),
            ).fetchone()
            != (spent,) * 4
        ):
            bad["quota"] += 1
    conn.execute(
        "CREATE TEMP TABLE debits AS SELECT UserId,Reference,count(*) n,sum(AmountCents) amount FROM CreditLedger GROUP BY UserId,Reference"
    )
    conn.execute("CREATE UNIQUE INDEX temp.debit_idx ON debits(UserId,Reference)")
    bad["ledger"] = (
        one("""SELECT count(*) FROM UsageLogs l LEFT JOIN debits d ON d.UserId=l.UserId AND d.Reference=l.IdempotencyKey
                        WHERE d.n IS NULL OR d.n<>1 OR d.amount<>-l.Cost""")
    )
    bad["reservations"] = (
        one("""SELECT count(*) FROM UsageLogs l LEFT JOIN IdempotencyRecords i ON i.UserId=l.UserId AND i.ApiKeyId=l.ApiKeyId AND i.IdempotencyKey=l.IdempotencyKey
                        WHERE i.Id IS NULL OR i.Status<>'charged' OR i.Cost<>l.Cost OR i.TraceRequestId<>l.RequestId""")
    )
    counts = {
        table: one("SELECT count(*) FROM " + table)
        for table in ("UsageLogs", "CreditLedger", "IdempotencyRecords")
    }
    bad["counts"] = sum(abs(total - n) for n in counts.values())
    bad["integrity"] = int(one("PRAGMA quick_check") != "ok")
    conn.close()
    return dict(rows=counts, expected_atomic=total * COST, violations=dict(bad))


async def test(args):
    parent = Path(".cachetest/load").resolve()
    parent.mkdir(parents=True, exist_ok=True)
    root = Path(tempfile.mkdtemp(dir=parent))
    print(root, flush=True)
    exe = shutil.copy2(args.exe.resolve(), root)
    db = root / "soak.db"
    keys = {uid: "sk-" + secrets.token_hex(16) for uid in range(100, 100 + ACCOUNTS)}
    env = {k: v for k, v in os.environ.items() if not k.lower().endswith("_proxy")}
    env.update(
        ASPNETCORE_ENVIRONMENT="Production",
        YUSWITCH_ADMIN_PASSWORD=secrets.token_hex(24),
    )
    hits = bytearray(1)
    counters = collections.Counter()
    statuses = collections.Counter()
    hist = collections.Counter()
    samples = []

    async def answer(req):
        body = await req.json()
        tag = body["messages"][-1]["content"]
        i = int(tag[4:])
        if hits[i]:
            counters["duplicate_upstream"] += 1
        hits[i] = 1
        counters["upstream"] += 1
        counters["inflight"] += 1
        counters["peak_upstream"] = max(counters["peak_upstream"], counters["inflight"])
        await asyncio.sleep(args.delay / 1000)
        counters["inflight"] -= 1
        stream = body.get("stream", False)
        reply = dict(
            id="chatcmpl-" + tag,
            object="chat.completion" + (".chunk" if stream else ""),
            model="qa-chat",
            choices=[
                {
                    "index": 0,
                    ("delta" if stream else "message"): dict(
                        role="assistant", content="ok " + tag
                    ),
                    "finish_reason": "stop",
                }
            ],
            usage=dict(prompt_tokens=100, completion_tokens=40, total_tokens=140),
        )
        if stream:
            return web.Response(
                text="data: " + json.dumps(reply) + "\n\ndata: [DONE]\n\n",
                content_type="text/event-stream",
            )
        return web.json_response(reply)

    app = web.Application()
    app.router.add_post("/v1/chat/completions", answer)
    runner = web.AppRunner(app, access_log=None)
    await runner.setup()
    up = free_port()
    await web.TCPSite(runner, "127.0.0.1", up, backlog=512).start()
    base = "http://127.0.0.1:" + str(free_port())
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    with (
        (root / "server.log").open("w") as log,
        (root / "counter.log").open("w") as diag,
    ):

        def launch():
            return subprocess.Popen(
                [exe, "--headless", "--urls", base, "--Database:Path=" + str(db)],
                cwd=root,
                env=env,
                stdout=log,
                stderr=log,
                creationflags=flags,
            )

        async def ready():
            async with aiohttp.ClientSession(
                timeout=aiohttp.ClientTimeout(total=3)
            ) as probe:
                for _ in range(120):
                    if gateway.poll() is not None:
                        raise RuntimeError("Gateway exited, see server.log")
                    try:
                        async with probe.get(base + "/health") as resp:
                            if resp.status == 200:
                                return
                    except (aiohttp.ClientError, asyncio.TimeoutError):
                        pass
                    await asyncio.sleep(0.25)
                raise RuntimeError("Startup timeout")

        gateway = launch()
        try:
            await ready()
        finally:
            gateway.terminate()
            gateway.wait()
        seed(db, up, keys)
        gateway = launch()
        print(gateway.pid, base, flush=True)
        counter = None
        proc = psutil.Process(gateway.pid)
        try:
            await ready()
            if args.counters:
                counter = subprocess.Popen(
                    [
                        args.counters,
                        "collect",
                        "--process-id",
                        str(gateway.pid),
                        "--refresh-interval",
                        "5",
                        "--counters",
                        "System.Runtime",
                        "--format",
                        "csv",
                        "-o",
                        root / "gc.csv",
                    ],
                    stdout=diag,
                    stderr=diag,
                    creationflags=flags,
                )
            start = time.monotonic()

            def report():
                mi = proc.memory_info()
                elapsed = round(time.monotonic() - start, 2)
                percentiles = {}
                n = 0
                for ms, num in sorted(hist.items()):
                    n += num
                    for q in [50, 95, 99]:
                        if n * 100 >= q * counters["completed"]:
                            percentiles.setdefault(f"p{q}_ms", ms)
                sample = dict(
                    seconds=elapsed,
                    ok=counters["ok"],
                    statuses=dict(statuses),
                    **percentiles,
                    rss_mib=round(mi.rss / 2**20, 1),
                    private_mib=round(mi.private / 2**20, 1)
                    if hasattr(mi, "private")
                    else None,
                    threads=proc.num_threads(),
                    handles=proc.num_handles() if os.name == "nt" else proc.num_fds(),
                    tcp=len(proc.net_connections(kind="tcp")),
                    db_mib=round(db.stat().st_size / 2**20, 1),
                )
                samples.append(sample)
                print(json.dumps(sample), flush=True)
                with (root / "metrics.jsonl").open("a") as out:
                    print(json.dumps(sample), file=out)
                if shutil.disk_usage(root).free < 8 * 2**30 or mi.rss > 5 * 2**30:
                    raise RuntimeError("Safety limit on free disk or memory")

            async with aiohttp.ClientSession(
                connector=aiohttp.TCPConnector(limit=args.workers + 8),
                timeout=aiohttp.ClientTimeout(total=60),
            ) as client:

                async def submit(tag, headers, stream, changed=False):
                    try:
                        async with client.post(
                            base + "/v1/chat/completions",
                            json=dict(
                                model="qa-alias",
                                stream=stream,
                                messages=[dict(role="user", content=tag)],
                                max_tokens=64 if changed else 40,
                            ),
                            headers=headers,
                        ) as res:
                            raw = await res.text()
                            statuses[str(res.status)] += 1
                            if res.status == 409:
                                return "conflict"
                            if (
                                res.status == 200
                                and f'"ok {tag}"' in raw
                                and (not stream or "[DONE]" in raw)
                                and res.headers.get("X-Request-Id") == tag
                            ):
                                return "ok"
                    except (aiohttp.ClientError, asyncio.TimeoutError) as e:
                        statuses[type(e).__name__] += 1
                    return "error"

                async def worker():
                    while time.monotonic() - start < args.seconds:
                        i = len(hits)
                        hits.append(0)
                        tag = f"case{i}"
                        headers = {
                            "Authorization": "Bearer " + keys[100 + i % ACCOUNTS],
                            "X-Request-Id": tag,
                        }
                        if args.copies > 1 or i % 3:
                            headers["Idempotency-Key"] = f"idem{i}"
                        stream = i % 5 == 0
                        t = time.monotonic()
                        if args.copies == 1:
                            valid = await submit(tag, headers, stream) == "ok"
                        else:
                            # Race identical requests, then replay after completion.
                            # Streams have no cached body. A reused key with a
                            # different payload always has to fail.
                            race = await asyncio.gather(
                                *(
                                    submit(tag, headers, stream)
                                    for _ in range(args.copies)
                                )
                            )
                            replay = await submit(tag, headers, stream)
                            changed = await submit(tag, headers, stream, changed=True)
                            valid = (
                                "ok" in race
                                and "error" not in race
                                and (not stream or race.count("ok") == 1)
                                and replay == ("conflict" if stream else "ok")
                                and changed == "conflict"
                            )
                        if valid:
                            counters["ok"] += 1
                        elif counters["completed"] - counters["ok"] < 5:
                            print("unexpected result", tag, dict(statuses), flush=True)
                        hist[round((time.monotonic() - t) * 1000)] += 1
                        counters["completed"] += 1

                job = asyncio.gather(
                    *(worker() for _ in range(args.workers // args.copies))
                )
                while not job.done():
                    await asyncio.wait([job], timeout=15)
                    report()
                await job
            elapsed = time.monotonic() - start
            await asyncio.sleep(args.idle)
            report()
            sent = len(hits) - 1
            result = dict(
                seconds=elapsed,
                workers=args.workers,
                delay_ms=args.delay,
                requests=sent,
                rps=round(sent / elapsed, 2),
                stats=dict(counters),
                statuses=dict(statuses),
                latency_ms={str(k): v for k, v in hist.items()},
                copies=args.copies,
                reconcile=reconcile(db, sent, keys, args.copies),
            )
            (root / "result.json").write_text(
                json.dumps(result, indent=2), encoding="utf8"
            )
            del result["latency_ms"]
            print(json.dumps(result), flush=True)
            if (
                not sent
                or sent != counters["ok"]
                or hits.count(0) != 1
                or counters["duplicate_upstream"]
                or any(result["reconcile"]["violations"].values())
            ):
                raise RuntimeError("Reconciliation failed")
        finally:
            gateway.terminate()
            gateway.wait()
            if counter:
                try:
                    counter.wait(8)
                except subprocess.TimeoutExpired:
                    counter.terminate()
                    counter.wait()
            await runner.cleanup()


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument(
        "exe", type=Path, help="Self-contained, single-file YuSwitch executable"
    )
    ap.add_argument("--seconds", type=int, default=1800)
    ap.add_argument("--workers", type=int, default=128)
    ap.add_argument(
        "--copies",
        type=int,
        default=1,
        choices=range(1, 17),
        help="Race this many copies per logical request, then test replay and conflict when >1",
    )
    ap.add_argument(
        "--delay", type=int, default=180, help="Mock response delay in milliseconds"
    )
    ap.add_argument(
        "--idle", type=int, default=30, help="Post-test idle time before final sample"
    )
    ap.add_argument("--counters", type=Path, help="Optional path to dotnet-counters")
    args = ap.parse_args()
    if (
        min(args.seconds, args.workers) < 1
        or args.workers > 512
        or min(args.delay, args.idle) < 0
    ):
        ap.error(
            "Use positive duration, 1..512 workers, non-negative delay and idle time."
        )
    if args.workers % args.copies:
        ap.error("--workers must be a multiple of --copies")
    asyncio.run(test(args))
