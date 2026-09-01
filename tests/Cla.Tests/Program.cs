using System.Text;
using System.Text.Json;
using Cla.Shared;

var tests = new List<(string Name, Func<Task> Run)>
{
    ("protocol valid", ProtocolValid),
    ("protocol metadata title", ProtocolTitle),
    ("engine exposes titled recent task", EngineTitleRecent),
    ("protocol unknown top-level rejected", ProtocolUnknown),
    ("protocol validates all actions", ProtocolAllActions),
    ("ledger dedupe/conflict", LedgerDedupeConflict),
    ("ledger concurrent claim", LedgerConcurrent),
    ("ledger torn tail recovery", LedgerTornTail),
    ("ledger interior corruption fails closed", LedgerCorrupt),
    ("engine execute + result", EngineExecute),
    ("invalid late action prevents action 1", EngineValidateBeforeAction),
    ("engine duplicate does not reexecute", EngineDuplicate),
    ("duplicate survives restart", EngineDuplicateRestart),
    ("invalid job tombstone conflicts with corrected same id", InvalidTombstoneConflict),
    ("restart nonterminal -> interrupted", RecoveryInterrupted),
    ("orphan terminal result closes commit gap", RecoveryOrphanResult),
    ("delivery lease exclusion + ack", DeliveryLease),
    ("cancel latch before queued execution", CancelLatch),
    ("action timeout", ActionTimeout),
    ("queued overall timeout prevents side effect", QueuedOverallTimeout),
    ("graceful shutdown recovers interrupted", GracefulShutdownInterrupted),
    ("protocol duplicate action id rejected", ProtocolDuplicateActionId),
    ("ledger invalid utf8 fails closed", LedgerInvalidUtf8),
    ("full ingest concurrent duplicate executes once", FullIngestConcurrentDuplicate),
    ("full ingest same id different bytes conflicts", FullIngestConcurrentConflict),
    ("terminal missing result reconstructed without replay", TerminalMissingResultRepair),
    ("terminal corrupt result reconstructed without replay", TerminalCorruptResultRepair),
    ("orphan interrupted result closes commit gap", RecoveryOrphanInterrupted),
    ("orphan mismatched result becomes interrupted", RecoveryMismatchedOrphan),
    ("result raw corruption repairs on demand", ResultRawRepair),
    ("visible proof cannot ack nonterminal", VisibleProofRejectsNonterminal),
    ("visible proof rejects terminal with no delivery attempt", VisibleProofRejectsUnattemptedTerminal),
    ("visible proof can recover attempted terminal delivery", VisibleProofTerminalAck),
    ("delivery release can be reclaimed", DeliveryReleaseReclaim),
    ("expired delivery lease can be reclaimed", DeliveryExpiredReclaim),
    ("ledger compaction preserves every identity", LedgerCompactionPreservesIdentity),
    ("oversized job rejected before ledger identity", OversizedJobRejectedBeforeClaim),
    ("unexpected validation exception becomes durable failed", UnexpectedValidationExceptionFailsDurably),
    ("process timeout preserves partial stdout artifact", ProcessTimeoutPreservesOutput),
    ("browser command idempotency and durable lifecycle", BrowserCommandLifecycle),
    ("three Work sessions remain independently addressable", ThreeWorkSessions),
    ("workspace checkpoint rollback and dispose", WorkspaceLifecycle),
};

var failed=0;
foreach(var t in tests)
{
    try { await t.Run(); Console.WriteLine($"PASS  {t.Name}"); }
    catch(Exception ex) { failed++; Console.WriteLine($"FAIL  {t.Name}: {ex}"); }
}
Console.WriteLine($"=== {tests.Count-failed}/{tests.Count} PASS ===");
return failed==0?0:1;

static string TempRoot() { var p=Path.Combine(Path.GetTempPath(),"cla-v3-tests",Guid.NewGuid().ToString("N"));Directory.CreateDirectory(p);return p; }
static byte[] JobBytes(string id, params string[] actions)
{
    var actionJson=string.Join(',',actions);
    var json = "{\"protocol_version\":3,\"job_id\":" + JsonSerializer.Serialize(id) + ",\"timeout_ms\":30000,\"actions\":[" + actionJson + "],\"metadata\":{}}";
    return Encoding.UTF8.GetBytes(json);
}
static string A(string id,string type,string pars,long? timeout=null)=>timeout is null?$"{{\"id\":\"{id}\",\"type\":\"{type}\",\"params\":{pars}}}":$"{{\"id\":\"{id}\",\"type\":\"{type}\",\"timeout_ms\":{timeout},\"params\":{pars}}}";
static void Assert(bool ok,string msg="assertion failed"){if(!ok)throw new Exception(msg);}
static async Task WaitTerminal(WorkerEngine e,string id,int ms=5000){var d=DateTime.UtcNow.AddMilliseconds(ms);while(DateTime.UtcNow<d){var r=e.GetRecord(id);if(r is not null&&WorkerEngine.IsTerminal(r.Status))return;await Task.Delay(20);}throw new TimeoutException(id);}
static string WriteJob(string root,string id,byte[] bytes){var p=Path.Combine(root,$"cla-job--{id}.aijob");File.WriteAllBytes(p,bytes);return p;}

static Task ProtocolValid(){var r=new CapabilityRegistry();var id="p-valid";var b=JobBytes(id,A("a1","core.sleep","{\"milliseconds\":1}"));var j=ProtocolValidator.ParseAndValidate(b,id,r);Assert(j.JobId==id&&j.Actions.Count==1);return Task.CompletedTask;}
static Task ProtocolTitle(){var r=new CapabilityRegistry();var id="p-title";var json="{\"protocol_version\":3,\"job_id\":\"p-title\",\"timeout_ms\":30000,\"actions\":[{\"id\":\"a1\",\"type\":\"core.sleep\",\"params\":{\"milliseconds\":1}}],\"metadata\":{\"title\":\"Human task title\"}}";var j=ProtocolValidator.ParseAndValidate(Encoding.UTF8.GetBytes(json),id,r);Assert(j.Metadata.GetProperty("title").GetString()=="Human task title");return Task.CompletedTask;}
static async Task EngineTitleRecent(){var root=TempRoot();var paths=new AppPaths(root);await using var e=new WorkerEngine(paths);var id="title-recent";var json="{\"protocol_version\":3,\"job_id\":\"title-recent\",\"timeout_ms\":30000,\"actions\":[{\"id\":\"a1\",\"type\":\"core.sleep\",\"params\":{\"milliseconds\":1}}],\"metadata\":{\"title\":\"Visible supervisor title\"}}";var p=WriteJob(root,id,Encoding.UTF8.GetBytes(json));await e.SubmitDownloadedJobAsync(id,p,null);await WaitTerminal(e,id);Assert(e.GetRecord(id)!.Title=="Visible supervisor title");var recent=e.RecentTasks(5);var text=JsonSerializer.Serialize(recent);Assert(text.Contains("Visible supervisor title"));}
static Task ProtocolUnknown(){var r=new CapabilityRegistry();var b=Encoding.UTF8.GetBytes("{\"protocol_version\":3,\"job_id\":\"x\",\"actions\":[{\"id\":\"a\",\"type\":\"core.sleep\",\"params\":{\"milliseconds\":1}}],\"metadata\":{},\"created_at\":\"no\"}");try{ProtocolValidator.ParseAndValidate(b,"x",r);throw new Exception("accepted unknown field");}catch(ProtocolException ex){Assert(ex.Code=="UNKNOWN_FIELD");}return Task.CompletedTask;}
static Task ProtocolAllActions(){var r=new CapabilityRegistry();var id="all-actions";var b=JobBytes(id,A("a1","core.sleep","{\"milliseconds\":1}"),A("a2","core.sleep","{\"milliseconds\":1,\"bogus\":true}"));try{ProtocolValidator.ParseAndValidate(b,id,r);throw new Exception("accepted invalid action 2");}catch(ProtocolException ex){Assert(ex.Code=="UNKNOWN_PARAM");}return Task.CompletedTask;}

static async Task LedgerDedupeConflict(){var root=TempRoot();var l=new JournalLedger(Path.Combine(root,"jobs.jsonl"));var sha=new string('a',64);Assert((await l.ClaimAsync("j",sha,null,1)).Disposition==ClaimDisposition.New);Assert((await l.ClaimAsync("j",sha,null,1)).Disposition==ClaimDisposition.Duplicate);Assert((await l.ClaimAsync("j",new string('b',64),null,1)).Disposition==ClaimDisposition.Conflict);}
static async Task LedgerConcurrent(){var root=TempRoot();var l=new JournalLedger(Path.Combine(root,"jobs.jsonl"));var tasks=Enumerable.Range(0,20).Select(_=>l.ClaimAsync("race",new string('c',64),null,1));var rs=await Task.WhenAll(tasks);Assert(rs.Count(x=>x.Disposition==ClaimDisposition.New)==1,"more than one new claim");}
static async Task LedgerTornTail(){var root=TempRoot();var p=Path.Combine(root,"jobs.jsonl");var l=new JournalLedger(p);await l.ClaimAsync("ok",new string('d',64),null,1);File.AppendAllText(p,"{\"op\":\"UPS");var l2=new JournalLedger(p);Assert(l2.Get("ok") is not null);Assert(Directory.GetFiles(root,"jobs.jsonl.torn-*").Length==1);}
static async Task LedgerCorrupt(){var root=TempRoot();var p=Path.Combine(root,"jobs.jsonl");var l=new JournalLedger(p);await l.ClaimAsync("ok",new string('e',64),null,1);File.AppendAllText(p,"{not-json}\n");try{_ = new JournalLedger(p);throw new Exception("corruption ignored");}catch(InvalidDataException){}}

static async Task EngineExecute(){var root=TempRoot();var paths=new AppPaths(root);await using var e=new WorkerEngine(paths);var id="exec";var target=Path.Combine(root,"hello.txt");var pars=JsonSerializer.Serialize(new{path=target,text="hello",overwrite=true,create_parent=true});var p=WriteJob(root,id,JobBytes(id,A("w","fs.write_text",pars),A("r","fs.read_text",JsonSerializer.Serialize(new{path=target,max_bytes=4096}))));var s=await e.SubmitDownloadedJobAsync(id,p,"test");await WaitTerminal(e,id);Assert(e.GetRecord(id)!.Status=="COMPLETED");Assert(File.ReadAllText(target)=="hello");Assert(File.Exists(paths.ResultPath(id)));}

static async Task EngineValidateBeforeAction(){var root=TempRoot();var paths=new AppPaths(root);await using var e=new WorkerEngine(paths);var id="prevalidate";var target=Path.Combine(root,"must-not-exist.txt");var first=A("w","fs.write_text",JsonSerializer.Serialize(new{path=target,text="bad",overwrite=true,create_parent=true}));var second=A("bad","core.sleep","{\"milliseconds\":1,\"bogus\":true}");var p=WriteJob(root,id,JobBytes(id,first,second));await e.SubmitDownloadedJobAsync(id,p,null);await WaitTerminal(e,id);Assert(e.GetRecord(id)!.Status=="FAILED");Assert(!File.Exists(target),"action 1 executed before late validation failure");}
static async Task EngineDuplicateRestart(){var root=TempRoot();var paths=new AppPaths(root);var id="dup-restart";var target=Path.Combine(root,"once.txt");var pars=JsonSerializer.Serialize(new{path=target,text="once",overwrite=false,create_parent=true});var p=WriteJob(root,id,JobBytes(id,A("w","fs.write_text",pars)));await using(var e=new WorkerEngine(paths)){await e.SubmitDownloadedJobAsync(id,p,null);await WaitTerminal(e,id);}var stamp=File.GetLastWriteTimeUtc(target);await Task.Delay(20);await using(var e2=new WorkerEngine(paths)){var r=await e2.SubmitDownloadedJobAsync(id,p,null);var prop=r.GetType().GetProperty("disposition")!.GetValue(r)?.ToString();Assert(prop=="duplicate");}Assert(File.GetLastWriteTimeUtc(target)==stamp);}
static async Task InvalidTombstoneConflict(){var root=TempRoot();var paths=new AppPaths(root);await using var e=new WorkerEngine(paths);var id="bad-then-fix";var bad=Encoding.UTF8.GetBytes($"{{\"protocol_version\":3,\"job_id\":\"{id}\",\"actions\":[{{\"id\":\"a\",\"type\":\"core.sleep\",\"params\":{{\"bogus\":1}}}}],\"metadata\":{{}}}}");var p=WriteJob(root,id,bad);await e.SubmitDownloadedJobAsync(id,p,null);await WaitTerminal(e,id);Assert(e.GetRecord(id)!.Status=="FAILED");var good=JobBytes(id,A("a","core.sleep","{\"milliseconds\":1}"));File.WriteAllBytes(p,good);try{await e.SubmitDownloadedJobAsync(id,p,null);throw new Exception("corrected same id was accepted");}catch(JobConflictException){}}
static async Task EngineDuplicate(){var root=TempRoot();var paths=new AppPaths(root);await using var e=new WorkerEngine(paths);var id="dup";var target=Path.Combine(root,"once.txt");var pars=JsonSerializer.Serialize(new{path=target,text="once",overwrite=false,create_parent=true});var p=WriteJob(root,id,JobBytes(id,A("w","fs.write_text",pars)));await e.SubmitDownloadedJobAsync(id,p,null);await WaitTerminal(e,id);var before=File.GetLastWriteTimeUtc(target);await Task.Delay(30);var result=await e.SubmitDownloadedJobAsync(id,p,null);var prop=result.GetType().GetProperty("disposition")!.GetValue(result)?.ToString();Assert(prop=="duplicate");Assert(File.GetLastWriteTimeUtc(target)==before);}
static async Task RecoveryInterrupted(){var root=TempRoot();var paths=new AppPaths(root);paths.EnsureAll();var l=new JournalLedger(paths.LedgerPath);await l.ClaimAsync("crash",new string('f',64),null,1);await l.MutateAsync("crash",r=>r.Status="RUNNING");await using var e=new WorkerEngine(paths);Assert(e.GetRecord("crash")!.Status=="INTERRUPTED");var doc=JsonSerializer.Deserialize<ResultDocument>(File.ReadAllText(paths.ResultPath("crash")),JsonDefaults.Options)!;Assert(doc.Status=="INTERRUPTED");}
static async Task RecoveryOrphanResult(){var root=TempRoot();var paths=new AppPaths(root);paths.EnsureAll();var sha=new string('1',64);var l=new JournalLedger(paths.LedgerPath);var claim=await l.ClaimAsync("gap",sha,null,1);await l.MutateAsync("gap",r=>{r.Status="RUNNING";r.Timestamps.StartedAt=DateTimeOffset.UtcNow;});var rs=new ResultStore(paths);rs.Write(new ResultDocument{JobId="gap",JobSha256=sha,Status="COMPLETED",Timestamps=new(){ReceivedAt=claim.Record.Timestamps.ReceivedAt,StartedAt=DateTimeOffset.UtcNow,FinishedAt=DateTimeOffset.UtcNow},Summary="done"});await using var e=new WorkerEngine(paths);Assert(e.GetRecord("gap")!.Status=="COMPLETED");}
static async Task DeliveryLease(){var root=TempRoot();var paths=new AppPaths(root);await using var e=new WorkerEngine(paths);var id="lease";var p=WriteJob(root,id,JobBytes(id,A("s","core.sleep","{\"milliseconds\":1}")));await e.SubmitDownloadedJobAsync(id,p,null);await WaitTerminal(e,id);Assert(await e.ClaimDeliveryAsync(id,"a",30000) is not null);Assert(await e.ClaimDeliveryAsync(id,"b",30000) is null);Assert(await e.AckDeliveryAsync(id,"a",false));Assert(e.GetRecord(id)!.Delivery.Status=="DELIVERED");}
static async Task CancelLatch(){var root=TempRoot();var paths=new AppPaths(root);await using var e=new WorkerEngine(paths);var p1=WriteJob(root,"block",JobBytes("block",A("s","core.sleep","{\"milliseconds\":350}")));var target=Path.Combine(root,"should-not-exist.txt");var pars=JsonSerializer.Serialize(new{path=target,text="bad",overwrite=true,create_parent=true});var p2=WriteJob(root,"cancelled",JobBytes("cancelled",A("w","fs.write_text",pars)));await e.SubmitDownloadedJobAsync("block",p1,null);await e.SubmitDownloadedJobAsync("cancelled",p2,null);Assert(await e.CancelAsync("cancelled"));await WaitTerminal(e,"cancelled",3000);Assert(e.GetRecord("cancelled")!.Status=="CANCELLED");Assert(!File.Exists(target));}
static async Task ActionTimeout(){var root=TempRoot();var paths=new AppPaths(root);await using var e=new WorkerEngine(paths);var id="timeout";var p=WriteJob(root,id,JobBytes(id,A("s","core.sleep","{\"milliseconds\":1000}",50)));await e.SubmitDownloadedJobAsync(id,p,null);await WaitTerminal(e,id);Assert(e.GetRecord(id)!.Status=="TIMED_OUT");}

static async Task QueuedOverallTimeout()
{
    var root=TempRoot();var paths=new AppPaths(root);await using var e=new WorkerEngine(paths);
    var blocker=WriteJob(root,"queue-block",JobBytes("queue-block",A("s","core.sleep","{\"milliseconds\":400}")));
    var id="queue-timeout";var target=Path.Combine(root,"must-not-run.txt");
    var pars=JsonSerializer.Serialize(new{path=target,text="bad",overwrite=true,create_parent=true});
    var bytes=Encoding.UTF8.GetBytes($"{{\"protocol_version\":3,\"job_id\":\"{id}\",\"timeout_ms\":50,\"actions\":[{A("w","fs.write_text",pars)}],\"metadata\":{{}}}}");
    var p=WriteJob(root,id,bytes);await e.SubmitDownloadedJobAsync("queue-block",blocker,null);await e.SubmitDownloadedJobAsync(id,p,null);
    await WaitTerminal(e,id,3000);Assert(e.GetRecord(id)!.Status=="TIMED_OUT");Assert(!File.Exists(target),"expired queued job executed a side effect");
}

static async Task GracefulShutdownInterrupted()
{
    var root=TempRoot();var paths=new AppPaths(root);var id="shutdown-interrupted";var p=WriteJob(root,id,JobBytes(id,A("s","core.sleep","{\"milliseconds\":30000}")));
    var e=new WorkerEngine(paths);await e.SubmitDownloadedJobAsync(id,p,null);
    var deadline=DateTime.UtcNow.AddSeconds(2);while(DateTime.UtcNow<deadline&&e.GetRecord(id)?.Status!="RUNNING")await Task.Delay(10);
    Assert(e.GetRecord(id)?.Status=="RUNNING","job did not reach RUNNING");await e.DisposeAsync();
    await using var e2=new WorkerEngine(paths);Assert(e2.GetRecord(id)!.Status=="INTERRUPTED","shutdown must recover as INTERRUPTED, not timeout");
}


static Task ProtocolDuplicateActionId()
{
    var registry=new CapabilityRegistry();var id="dup-action";
    var bytes=JobBytes(id,A("a","core.sleep","{\"milliseconds\":1}"),A("a","core.sleep","{\"milliseconds\":1}"));
    try{ProtocolValidator.ParseAndValidate(bytes,id,registry);throw new Exception("duplicate action id accepted");}
    catch(ProtocolException ex){Assert(ex.Code=="DUPLICATE_ACTION_ID");}
    return Task.CompletedTask;
}

static async Task LedgerInvalidUtf8()
{
    var root=TempRoot();var path=Path.Combine(root,"jobs.jsonl");var ledger=new JournalLedger(path);
    await ledger.ClaimAsync("utf8",new string('a',64),null,0);
    await using(var fs=new FileStream(path,FileMode.Append,FileAccess.Write,FileShare.Read)){await fs.WriteAsync(new byte[]{0xff,(byte)'\n'});fs.Flush(true);}
    try{_ = new JournalLedger(path);throw new Exception("invalid UTF-8 durable line ignored");}catch(InvalidDataException){}
}

static async Task FullIngestConcurrentDuplicate()
{
    var root=TempRoot();var paths=new AppPaths(root);await using var engine=new WorkerEngine(paths);var id="full-race";
    var target=Path.Combine(root,"once.txt");var pars=JsonSerializer.Serialize(new{path=target,text="once",overwrite=false,create_parent=true});
    var job=JobBytes(id,A("w","fs.write_text",pars));var dir=Path.Combine(root,"incoming");Directory.CreateDirectory(dir);
    var inputs=Enumerable.Range(0,20).Select(i=>{var d=Path.Combine(dir,i.ToString());Directory.CreateDirectory(d);return WriteJob(d,id,job);}).ToArray();
    var results=await Task.WhenAll(inputs.Select(async p=>
    {
        var deadline=DateTime.UtcNow.AddSeconds(5);
        while(true)
        {
            try{return await engine.SubmitDownloadedJobAsync(id,p,null);}
            catch(WorkerBusyException) when(DateTime.UtcNow<deadline){await Task.Delay(5);}
        }
    }));
    var accepted=results.Count(x=>x.GetType().GetProperty("disposition")!.GetValue(x)?.ToString()=="accepted");
    Assert(accepted==1,$"expected exactly one accepted ingest, got {accepted}");
    await WaitTerminal(engine,id);Assert(engine.GetRecord(id)!.Status=="COMPLETED");Assert(File.ReadAllText(target)=="once");
}

static async Task FullIngestConcurrentConflict()
{
    var root=TempRoot();var paths=new AppPaths(root);await using var engine=new WorkerEngine(paths);var id="full-conflict";
    var d1=Path.Combine(root,"a");var d2=Path.Combine(root,"b");Directory.CreateDirectory(d1);Directory.CreateDirectory(d2);
    var p1=WriteJob(d1,id,JobBytes(id,A("s","core.sleep","{\"milliseconds\":1}")));
    var p2=WriteJob(d2,id,JobBytes(id,A("s","core.sleep","{\"milliseconds\":2}")));
    var tasks=new[]{Task.Run(async()=>{try{await engine.SubmitDownloadedJobAsync(id,p1,null);return "accepted";}catch(JobConflictException){return "conflict";}}),Task.Run(async()=>{try{await engine.SubmitDownloadedJobAsync(id,p2,null);return "accepted";}catch(JobConflictException){return "conflict";}})};
    var result=await Task.WhenAll(tasks);Assert(result.Count(x=>x=="accepted")==1);Assert(result.Count(x=>x=="conflict")==1);
    await WaitTerminal(engine,id);
}

static async Task TerminalMissingResultRepair()
{
    var root=TempRoot();var paths=new AppPaths(root);var id="repair-missing";var target=Path.Combine(root,"once.txt");
    var pars=JsonSerializer.Serialize(new{path=target,text="once",overwrite=false,create_parent=true});var p=WriteJob(root,id,JobBytes(id,A("w","fs.write_text",pars)));
    await using(var engine=new WorkerEngine(paths)){await engine.SubmitDownloadedJobAsync(id,p,null);await WaitTerminal(engine,id);}
    var stamp=File.GetLastWriteTimeUtc(target);File.Delete(paths.ResultPath(id));await Task.Delay(20);
    await using var recovered=new WorkerEngine(paths);var record=recovered.GetRecord(id)!;Assert(record.Status=="COMPLETED");Assert(File.Exists(paths.ResultPath(id)));Assert(File.GetLastWriteTimeUtc(target)==stamp,"terminal repair replayed side effect");
    var doc=JsonSerializer.Deserialize<ResultDocument>(File.ReadAllText(paths.ResultPath(id)),JsonDefaults.Options)!;Assert(doc.Metadata.ContainsKey("reconstructed_terminal_result"));
}

static async Task TerminalCorruptResultRepair()
{
    var root=TempRoot();var paths=new AppPaths(root);var id="repair-corrupt";var p=WriteJob(root,id,JobBytes(id,A("s","core.sleep","{\"milliseconds\":1}")));
    await using(var engine=new WorkerEngine(paths)){await engine.SubmitDownloadedJobAsync(id,p,null);await WaitTerminal(engine,id);}
    File.WriteAllText(paths.ResultPath(id),"{corrupt");
    await using var recovered=new WorkerEngine(paths);Assert(recovered.GetRecord(id)!.Status=="COMPLETED");
    using var json=JsonDocument.Parse(File.ReadAllText(paths.ResultPath(id)));Assert(json.RootElement.GetProperty("status").GetString()=="COMPLETED");
}

static async Task RecoveryOrphanInterrupted()
{
    var root=TempRoot();var paths=new AppPaths(root);paths.EnsureAll();var id="orphan-int";var sha=new string('2',64);var ledger=new JournalLedger(paths.LedgerPath);
    var claim=await ledger.ClaimAsync(id,sha,null,1);await ledger.MutateAsync(id,r=>{r.Status="RUNNING";r.TotalActions=1;r.CurrentAction=0;r.CurrentActionId="a";r.Timestamps.StartedAt=DateTimeOffset.UtcNow;});
    new ResultStore(paths).Write(new ResultDocument{JobId=id,JobSha256=sha,Status="INTERRUPTED",Timestamps=new(){ReceivedAt=claim.Record.Timestamps.ReceivedAt,StartedAt=DateTimeOffset.UtcNow,FinishedAt=DateTimeOffset.UtcNow},Summary="crashed",Error=new(){Code="INTERRUPTED",Message="crashed",Phase="recovery"}});
    await using var engine=new WorkerEngine(paths);Assert(engine.GetRecord(id)!.Status=="INTERRUPTED");
}

static async Task RecoveryMismatchedOrphan()
{
    var root=TempRoot();var paths=new AppPaths(root);paths.EnsureAll();var id="orphan-mismatch";var sha=new string('3',64);var ledger=new JournalLedger(paths.LedgerPath);
    var claim=await ledger.ClaimAsync(id,sha,null,1);await ledger.MutateAsync(id,r=>{r.Status="RUNNING";r.TotalActions=1;r.CurrentAction=0;r.CurrentActionId="a";r.Timestamps.StartedAt=DateTimeOffset.UtcNow;});
    new ResultStore(paths).Write(new ResultDocument{JobId=id,JobSha256=new string('4',64),Status="COMPLETED",Timestamps=new(){ReceivedAt=claim.Record.Timestamps.ReceivedAt,FinishedAt=DateTimeOffset.UtcNow},Summary="wrong sha"});
    await using var engine=new WorkerEngine(paths);Assert(engine.GetRecord(id)!.Status=="INTERRUPTED","mismatched orphan must not close commit gap as completed");
}

static async Task ResultRawRepair()
{
    var root=TempRoot();var paths=new AppPaths(root);await using var engine=new WorkerEngine(paths);var id="raw-repair";var p=WriteJob(root,id,JobBytes(id,A("s","core.sleep","{\"milliseconds\":1}")));
    await engine.SubmitDownloadedJobAsync(id,p,null);await WaitTerminal(engine,id);File.WriteAllText(paths.ResultPath(id),"not json");
    var raw=engine.GetResultRaw(id);using var doc=JsonDocument.Parse(raw);Assert(doc.RootElement.GetProperty("status").GetString()=="COMPLETED");Assert(doc.RootElement.GetProperty("metadata").GetProperty("reconstructed_terminal_result").GetBoolean());
}

static async Task VisibleProofRejectsNonterminal()
{
    var root=TempRoot();var paths=new AppPaths(root);await using var engine=new WorkerEngine(paths);var sha=new string('5',64);await engine.Ledger.ClaimAsync("nonterminal-proof",sha,null,0);
    Assert(!await engine.AckDeliveryAsync("nonterminal-proof","proof",true),"visible proof acknowledged a nonterminal job");
}

static async Task VisibleProofRejectsUnattemptedTerminal()
{
    var root=TempRoot();var paths=new AppPaths(root);await using var engine=new WorkerEngine(paths);var id="proof-unattempted";var p=WriteJob(root,id,JobBytes(id,A("s","core.sleep","{\"milliseconds\":1}")));
    await engine.SubmitDownloadedJobAsync(id,p,null);await WaitTerminal(engine,id);Assert(!await engine.AckDeliveryAsync(id,"proof",true),"visible proof must not acknowledge a result that was never attempted");
}

static async Task VisibleProofTerminalAck()
{
    var root=TempRoot();var paths=new AppPaths(root);await using var engine=new WorkerEngine(paths);var id="proof-terminal";var p=WriteJob(root,id,JobBytes(id,A("s","core.sleep","{\"milliseconds\":1}")));
    await engine.SubmitDownloadedJobAsync(id,p,null);await WaitTerminal(engine,id);Assert(await engine.ClaimDeliveryAsync(id,"old-session",30000) is not null);Assert(await engine.AckDeliveryAsync(id,"proof",true));Assert(engine.GetRecord(id)!.Delivery.Status=="DELIVERED");
}

static async Task DeliveryReleaseReclaim()
{
    var root=TempRoot();var paths=new AppPaths(root);await using var engine=new WorkerEngine(paths);var id="release-reclaim";var p=WriteJob(root,id,JobBytes(id,A("s","core.sleep","{\"milliseconds\":1}")));
    await engine.SubmitDownloadedJobAsync(id,p,null);await WaitTerminal(engine,id);Assert(await engine.ClaimDeliveryAsync(id,"a",30000) is not null);Assert(await engine.ReleaseDeliveryAsync(id,"a"));Assert(await engine.ClaimDeliveryAsync(id,"b",30000) is not null);
}

static async Task DeliveryExpiredReclaim()
{
    var root=TempRoot();var paths=new AppPaths(root);await using var engine=new WorkerEngine(paths);var id="expired-reclaim";var p=WriteJob(root,id,JobBytes(id,A("s","core.sleep","{\"milliseconds\":1}")));
    await engine.SubmitDownloadedJobAsync(id,p,null);await WaitTerminal(engine,id);Assert(await engine.Ledger.ClaimDeliveryAsync(id,"a",TimeSpan.FromMilliseconds(20)) is not null);await Task.Delay(60);Assert(await engine.Ledger.ClaimDeliveryAsync(id,"b",TimeSpan.FromSeconds(1)) is not null);
}


static async Task LedgerCompactionPreservesIdentity()
{
    var root=TempRoot();var path=Path.Combine(root,"jobs.jsonl");
    var ledger=new JournalLedger(path,4_096);
    var expected=new Dictionary<string,string>(StringComparer.Ordinal);
    for(var i=0;i<80;i++)
    {
        var id=$"compact-{i:D3}";var sha=HashUtil.Sha256Hex(Encoding.UTF8.GetBytes(id));expected[id]=sha;
        Assert((await ledger.ClaimAsync(id,sha,null,1)).Disposition==ClaimDisposition.New);
        for(var j=0;j<4;j++) await ledger.MutateAsync(id,r=>{r.Status=j%2==0?"VALIDATED":"RUNNING";r.TotalActions=1;r.CurrentAction=j%2==0?null:0;r.CurrentActionId=j%2==0?null:"a";r.Timestamps.StartedAt??=DateTimeOffset.UtcNow;});
    }
    var before=new FileInfo(path).Length;
    var reloaded=new JournalLedger(path,4_096);
    foreach(var kv in expected)
    {
        var rec=reloaded.Get(kv.Key);Assert(rec is not null&&rec.Sha256==kv.Value,$"lost tombstone {kv.Key}");
        Assert((await reloaded.ClaimAsync(kv.Key,kv.Value,null,1)).Disposition==ClaimDisposition.Duplicate,$"dedupe lost {kv.Key}");
        Assert((await reloaded.ClaimAsync(kv.Key,new string('f',64),null,1)).Disposition==ClaimDisposition.Conflict,$"conflict lost {kv.Key}");
    }
    var after=new FileInfo(path).Length;
    Assert(after<=before+65_536,"compaction caused unbounded journal growth");
}


static async Task OversizedJobRejectedBeforeClaim()
{
    var root=TempRoot();var paths=new AppPaths(root);await using var engine=new WorkerEngine(paths);var id="too-large";var p=Path.Combine(root,$"cla-job--{id}.aijob");
    await using(var f=new FileStream(p,FileMode.CreateNew,FileAccess.Write,FileShare.Read)){f.SetLength(WorkerEngine.MaxJobBytes+1);}
    try{await engine.SubmitDownloadedJobAsync(id,p,null);throw new Exception("oversized job accepted");}
    catch(ProtocolException ex){Assert(ex.Code=="JOB_TOO_LARGE");}
    Assert(engine.GetRecord(id) is null,"oversized pre-admission rejection must not consume job identity");
}

static async Task UnexpectedValidationExceptionFailsDurably()
{
    var root=TempRoot();var paths=new AppPaths(root);var registry=new CapabilityRegistry([new ThrowingValidationCapability()]);await using var engine=new WorkerEngine(paths,registry);var id="validation-exception";
    var p=WriteJob(root,id,JobBytes(id,A("a","test.validation_throw","{}")));
    var response=await engine.SubmitDownloadedJobAsync(id,p,null);await WaitTerminal(engine,id);var rec=engine.GetRecord(id)!;
    Assert(rec.Status=="FAILED");Assert(rec.Error?.Code=="VALIDATION_EXCEPTION");Assert(File.Exists(paths.ResultPath(id)));
}

static async Task ProcessTimeoutPreservesOutput()
{
    if(!OperatingSystem.IsWindows()) return;
    var root=TempRoot();var paths=new AppPaths(root);await using var engine=new WorkerEngine(paths);var id="process-timeout-artifact";
    var pars=JsonSerializer.Serialize(new{file="powershell.exe",args=new[]{"-NoProfile","-NonInteractive","-Command","[Console]::Out.WriteLine('PARTIAL_BEFORE_TIMEOUT'); Start-Sleep -Seconds 10"},max_output_bytes=1048576});
    var p=WriteJob(root,id,JobBytes(id,A("proc","process.run",pars,500)));
    await engine.SubmitDownloadedJobAsync(id,p,null);await WaitTerminal(engine,id,10000);Assert(engine.GetRecord(id)!.Status=="TIMED_OUT");
    var doc=JsonSerializer.Deserialize<ResultDocument>(File.ReadAllText(paths.ResultPath(id)),JsonDefaults.Options)!;
    var stdout=doc.Artifacts.FirstOrDefault(a=>a.Name.Contains("stdout",StringComparison.OrdinalIgnoreCase));var stdoutPath=stdout?.Path;Assert(stdoutPath is not null&&File.Exists(stdoutPath),"partial stdout artifact missing from result");
    Assert(File.ReadAllText(stdoutPath!).Contains("PARTIAL_BEFORE_TIMEOUT"),"partial stdout was not preserved");
}

static Task BrowserCommandLifecycle()
{
    var root=TempRoot();var paths=new AppPaths(root);var services=new OrchestrationServices(paths);var payload=JsonSerializer.SerializeToElement(new{work_id="work-test",prompt="harmless",goal=true},JsonDefaults.Options);
    var first=services.BrowserCommands.Create("work.spawn","same-spawn","work-test",payload);var second=services.BrowserCommands.Create("work.spawn","same-spawn","work-test",payload);Assert(first.CommandId==second.CommandId,"idempotency key created duplicate browser commands");
    Assert(services.BrowserCommands.Claim(first.CommandId,"extension-test",42,"https://chatgpt.com/" ) is not null);Assert(services.BrowserCommands.Bind(first.CommandId,"extension-test",42,"https://chatgpt.com/c/new") is not null);var done=services.BrowserCommands.Complete(first.CommandId,"extension-test",JsonSerializer.SerializeToElement(new{state="RUNNING"},JsonDefaults.Options),42,"https://chatgpt.com/c/new");Assert(done?.State=="COMPLETED");
    var reloaded=new BrowserCommandStore(paths);Assert(reloaded.Get(first.CommandId)?.State=="COMPLETED");Assert(reloaded.Pending().Count==0);
    var retry=reloaded.Create("work.send","restart-send","work-test",payload);Assert(reloaded.Claim(retry.CommandId,"old-extension",42,null) is not null);Assert(reloaded.ReconcileForSession("new-extension")==1);Assert(reloaded.Get(retry.CommandId)?.State=="INTERRUPTED");Assert(reloaded.Claim(retry.CommandId,"new-extension",42,null) is not null);return Task.CompletedTask;
}

static Task ThreeWorkSessions()
{
    var root=TempRoot();var paths=new AppPaths(root);var services=new OrchestrationServices(paths);var ids=new HashSet<string>();
    for(var i=0;i<3;i++){var work=services.WorkSessions.CreateOrGet(new WorkSessionRequest($"task-{i}",true,"gpt-5.6-luna","max",$"workspace-{i}",[], $"worker-{i}", i==0?"hunter":i==1?"fixer":"verifier",$"parallel-{i}"));Assert(ids.Add(work.WorkId));services.WorkSessions.Report(work.WorkId,"RUNNING",100+i,$"https://chatgpt.com/c/{work.WorkId}",null,null);}
    var reloaded=new WorkSessionRegistry(paths);Assert(reloaded.Snapshot().Count==3);Assert(reloaded.Snapshot().All(x=>x.State=="RUNNING"&&x.TabId is not null));return Task.CompletedTask;
}

static Task WorkspaceLifecycle()
{
    var root=TempRoot();var repo=Path.Combine(root,"repo");Directory.CreateDirectory(repo);RunGit(repo,"init");RunGit(repo,"config","user.email","cla-tests@example.invalid");RunGit(repo,"config","user.name","CLA Tests");File.WriteAllText(Path.Combine(repo,"tracked.txt"),"before\n");RunGit(repo,"add","tracked.txt");RunGit(repo,"commit","-m","initial");
    var paths=new AppPaths(Path.Combine(root,"data"));var manager=new WorkspaceManager(paths);var workspace=manager.CreateAsync(repo,"workspace-test","agent/workspace-test",null,null,CancellationToken.None).GetAwaiter().GetResult();File.WriteAllText(Path.Combine(workspace.Path,"tracked.txt"),"after\n");var checkpoint=manager.CheckpointAsync(workspace.WorkspaceId,"before rollback",CancellationToken.None).GetAwaiter().GetResult();File.WriteAllText(Path.Combine(workspace.Path,"tracked.txt"),"changed\n");var rolled=manager.RollbackAsync(workspace.WorkspaceId,checkpoint.CheckpointId,true,false,CancellationToken.None).GetAwaiter().GetResult();Assert(File.ReadAllText(Path.Combine(workspace.Path,"tracked.txt")).Trim()=="before","rollback did not restore checkpoint HEAD");Assert(!rolled.Dirty);var disposed=manager.DisposeAsync(workspace.WorkspaceId,true,CancellationToken.None).GetAwaiter().GetResult();Assert(disposed.State=="DISPOSED");return Task.CompletedTask;
}

static void RunGit(string cwd, params string[] args)
{
    var psi=new System.Diagnostics.ProcessStartInfo("git"){WorkingDirectory=cwd,UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};foreach(var arg in args)psi.ArgumentList.Add(arg);using var p=System.Diagnostics.Process.Start(psi)!;var output=p.StandardOutput.ReadToEnd()+p.StandardError.ReadToEnd();p.WaitForExit();if(p.ExitCode!=0)throw new Exception($"git {string.Join(' ',args)} failed: {output}");
}

file sealed class ThrowingValidationCapability : ICapability
{
    public string Type => "test.validation_throw";
    public void Validate(ActionSpec action) => throw new InvalidOperationException("synthetic validator failure");
    public Task<CapabilityOutcome> ExecuteAsync(ActionSpec action, CapabilityContext context, CancellationToken ct) => throw new Exception("must never execute");
}
