using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace LapCatCounter.Leaderboard;

internal sealed record LeaderboardSettings
{
    public int Format { get; init; } = 1;
    public bool Enabled { get; init; }
    public string ServerUrl { get; init; } = "https://grimyra.com/";
    public string RecoveryCode { get; init; } = "";
    public string CredentialServer { get; init; } = "";
    public string Username { get; init; } = "";
    public string PendingUsername { get; init; } = "";
    public ProfileReply? CachedProfile { get; init; }
}
internal interface ILeaderboardSettingsStore
{
    LeaderboardSettings Load();
    void Save(LeaderboardSettings settings);
}
internal sealed class LeaderboardSettingsStore(string directory) : ILeaderboardSettingsStore
{
    private readonly string path = Path.Combine(directory,"LeaderboardSettings.json");
    public LeaderboardSettings Load() => File.Exists(path)
        ? JsonSerializer.Deserialize<LeaderboardSettings>(File.ReadAllText(path)) ?? throw new IOException("Leaderboard settings are unreadable; the original file was preserved.")
        : new();
    public void Save(LeaderboardSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path+".tmp",JsonSerializer.Serialize(settings));
        File.Move(path+".tmp",path,true);
    }
}
internal sealed class LeaderboardRequestException(string message, bool unavailable = false,string errorCode = "REQUEST_FAILED") : Exception(message)
{
    public bool Unavailable { get; } = unavailable;
    public string ErrorCode { get; } = errorCode;
}
internal sealed record LeaderboardView(LeaderboardSettings Settings, LeaderboardReply? Board, string Status, bool ServerDown,string ErrorCode = "",string Action = "");

internal sealed class LeaderboardClient : IDisposable
{
    public static readonly TimeSpan UploadInterval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan ViewInterval = TimeSpan.FromSeconds(30);
    private sealed record Command(string Kind, string Value = "", bool Enabled = false);
    private readonly ILeaderboardSettingsStore store;
    private readonly Func<CancellationToken,Task<LeaderboardTotals>> readTotals;
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly Channel<Command> commands = Channel.CreateUnbounded<Command>(new UnboundedChannelOptions { SingleReader=true,AllowSynchronousContinuations=false });
    private readonly CancellationTokenSource stopping = new();
    private readonly PeriodicTimer timer;
    private readonly PeriodicTimer viewTimer;
    private readonly Task worker;
    private readonly object consentLock = new();
    private readonly System.Collections.Generic.List<CancellationTokenSource> retiredRequests = new();
    private CancellationTokenSource requests = new();
    private LeaderboardSettings settings;
    private volatile LeaderboardView view;
    private volatile bool consent;
    private int busy;
    private int disposed;
    private int viewing;
    private string board = "total";
    private string activeAction = "";
    private bool checkedApi;
    public LeaderboardView View => view;
    public bool Enabled => consent;
    public bool Busy => Volatile.Read(ref busy)!=0;

    public LeaderboardClient(ILeaderboardSettingsStore store,Func<CancellationToken,Task<LeaderboardTotals>> readTotals,
        HttpClient? http = null,TimeSpan? testInterval = null,TimeSpan? testViewInterval = null)
    {
        this.store=store; this.readTotals=readTotals;
        settings=store.Load();
        if(settings.Format!=1 || (settings.RecoveryCode.Length>0 && (!LeaderboardProtocol.ValidCode(settings.RecoveryCode)||settings.CredentialServer.Length==0)))
            throw new IOException("Unsupported or damaged leaderboard settings; the original file was preserved.");

        var official = "https://tomephone.cc";
        if(string.Equals(settings.ServerUrl.TrimEnd('/'),official,StringComparison.OrdinalIgnoreCase) &&
            (settings.CredentialServer.Length==0 || string.Equals(settings.CredentialServer.TrimEnd('/'),official,StringComparison.OrdinalIgnoreCase)))
        {
            var migrated=settings with { ServerUrl="https://grimyra.com/",
                CredentialServer=settings.CredentialServer.Length==0 ? "" : "https://grimyra.com/" };
            store.Save(migrated);
            settings=migrated;
        }
        consent=settings.Enabled;
        ownsHttp=http is null;
        this.http=http ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect=false,UseCookies=false,CheckCertificateRevocationList=true }) { Timeout=TimeSpan.FromSeconds(10) };
        view=new(settings,null,consent?"Online mode enabled. Automatic sync is every five minutes from plugin load.":"Public leaderboard available. Sharing your own totals is off.",false);
        timer=new PeriodicTimer(testInterval ?? UploadInterval);
        viewTimer=new PeriodicTimer(testViewInterval ?? ViewInterval);
        worker=Task.Run(Run);
    }
    public void SetEnabled(bool enabled)
    {
        lock(consentLock)
        {
            consent=enabled;
            if(!enabled) requests.Cancel();
            else if(requests.IsCancellationRequested)
            {
                retiredRequests.Add(requests); requests=new();
            }
        }
        if(!commands.Writer.TryWrite(new("consent",Enabled:enabled)))
            Publish("Settings queue is busy. Please try again.");
    }
    public void SetViewing(bool visible)
    {
        if (Interlocked.Exchange(ref viewing,visible ? 1 : 0) == 0 && visible)
            Refresh("total");
    }
    public bool SetServer(string url)=>Queue(new("server",url));
    public bool Create(string username)=>Queue(new("create",username.Trim()));
    public bool Recover(string code)=>Queue(new("recover",code.Trim()));
    public bool Refresh(string selectedBoard)=>Queue(new("refresh",selectedBoard));
    public bool DeleteEntry()=>Queue(new("delete"));
    public bool ForgetLocal()=>Queue(new("forget"));
    private bool Queue(Command command)
    {
        if(Volatile.Read(ref disposed)!=0||Interlocked.CompareExchange(ref busy,1,0)!=0) return false;
        if(commands.Writer.TryWrite(command)) return true;
        Interlocked.Exchange(ref busy,0); return false;
    }
    private async Task Run()
    {
        var cancellation=stopping.Token;
        try
        {
            var tick=timer.WaitForNextTickAsync(cancellation).AsTask();
            var viewTick=viewTimer.WaitForNextTickAsync(cancellation).AsTask();
            var available=commands.Reader.WaitToReadAsync(cancellation).AsTask();
            while(!cancellation.IsCancellationRequested)
            {
                await Task.WhenAny(tick,viewTick,available).ConfigureAwait(false);
                if(available.IsCompleted)
                {
                    if(!await available.ConfigureAwait(false)) break;
                    if(commands.Reader.TryRead(out var command))
                    {
                        Interlocked.Exchange(ref busy,1);
                        await Safely(()=>Process(command),cancellation).ConfigureAwait(false);
                        Interlocked.Exchange(ref busy,0);
                    }
                    available=commands.Reader.WaitToReadAsync(cancellation).AsTask();
                }
                if(viewTick.IsCompleted)
                {
                    if(!await viewTick.ConfigureAwait(false)) break;
                    if(Volatile.Read(ref viewing)!=0 && Interlocked.CompareExchange(ref busy,1,0)==0)
                    {
                        await Safely(ViewCycle,cancellation).ConfigureAwait(false);
                        Interlocked.Exchange(ref busy,0);
                    }
                    viewTick=viewTimer.WaitForNextTickAsync(cancellation).AsTask();
                }
                if(tick.IsCompleted)
                {
                    if(!await tick.ConfigureAwait(false)) break;
                    if(Interlocked.CompareExchange(ref busy,1,0)==0)
                    {
                        await Safely(AutomaticCycle,cancellation).ConfigureAwait(false);
                        Interlocked.Exchange(ref busy,0);
                    }
                    tick=timer.WaitForNextTickAsync(cancellation).AsTask();
                }
            }
        }
        catch(OperationCanceledException) when(cancellation.IsCancellationRequested) { }
    }
    private async Task Safely(Func<Task> action,CancellationToken cancellation)
    {
        try { await action().ConfigureAwait(false); }
        catch(OperationCanceledException) when(cancellation.IsCancellationRequested) { }
        catch(OperationCanceledException) when(!consent && activeAction != "public") { Publish("Sharing is off. You can still view the public leaderboard."); }
        catch(LeaderboardRequestException ex) { Publish(ex.Message,ex.Unavailable,errorCode:ex.ErrorCode); }
        catch(HttpRequestException) { checkedApi=false; Publish(LeaderboardProtocol.Unavailable,true,errorCode:"SERVER_UNAVAILABLE"); }
        catch(OperationCanceledException) { checkedApi=false; Publish(LeaderboardProtocol.Unavailable,true,errorCode:"SERVER_UNAVAILABLE"); }
        catch(ArgumentException ex) { Publish(ex.Message,errorCode:"INVALID_ADDRESS"); }
        catch(JsonException) { checkedApi=false; Publish(LeaderboardProtocol.Unavailable,true,errorCode:"SERVER_UNAVAILABLE"); }
        catch(IOException) { consent=false; Publish("Could not save leaderboard settings. Publishing has stopped; local lap statistics are unchanged.",errorCode:"LOCAL_STORAGE_ERROR"); }
        catch(Exception) { Publish("The leaderboard operation could not be completed. Local lap tracking continues.",errorCode:"REQUEST_FAILED"); }
    }
    private void Save(LeaderboardSettings updated) { store.Save(updated); settings=updated; }
    private void Publish(string message,bool down=false,LeaderboardReply? result=null,string errorCode="")
        => view=new(settings,result ?? view.Board,message,down,errorCode,activeAction);
    private CancellationTokenSource RequestCancellation()
    {
        lock(consentLock)
        {
            if(!consent) throw new OperationCanceledException();
            return CancellationTokenSource.CreateLinkedTokenSource(stopping.Token,requests.Token);
        }
    }
    private async Task Process(Command command)
    {
        activeAction=command.Kind;
        Publish("Processing...");
        if(command.Kind=="consent")
        {
            Save(settings with { Enabled=consent });
            if (!consent && view.Board is { } previous)
                view = view with { Board = previous with { Me = null,
                    Entries = previous.Entries.Where(row=>row.Rank<=20).Select(row=>row with { IsYou=false }).ToArray() } };
            Publish(consent?"Choose a username or recover an existing profile below.":"Sharing is off. You can still view the public leaderboard."); return;
        }
        if(command.Kind=="server")
        {
            var url=LeaderboardProtocol.ServerUri(command.Value).AbsoluteUri;
            if(settings.RecoveryCode.Length>0&&settings.CredentialServer!=url)
                throw new LeaderboardRequestException("Your saved code belongs to another server. Forget it locally before changing servers.");
            Save(settings with { ServerUrl=url }); checkedApi=false;
            Publish("Server address saved. Open the Leaderboard tab to view its public entries."); return;
        }
        if(command.Kind=="forget")
        {
            consent=false;
            lock(consentLock) requests.Cancel();
            Save(new LeaderboardSettings { ServerUrl=settings.ServerUrl });
            view=new(settings,null,"Saved profile forgotten locally. The server entry is unchanged.",false); return;
        }
        if(command.Kind=="refresh" && !consent)
        {
            if(!LeaderboardProtocol.ValidBoard(command.Value)) return;
            board=command.Value;
            await FetchPublic().ConfigureAwait(false);
            return;
        }
        using var requestCancellation=RequestCancellation(); var ct=requestCancellation.Token;
        await CheckApi(ct).ConfigureAwait(false);
        if(command.Kind=="create")
        {
            if(!LeaderboardProtocol.ValidName(command.Value)) throw new LeaderboardRequestException("Choose 3-24 letters, numbers, underscores or hyphens.",errorCode:"INVALID_USERNAME");
            if(settings.Username.Length>0) throw new LeaderboardRequestException("This installation already has a leaderboard profile.");
            if(settings.RecoveryCode.Length==0)
                Save(settings with { RecoveryCode=LeaderboardProtocol.GenerateCode(),CredentialServer=BaseUri().AbsoluteUri,PendingUsername=command.Value });
            else
            {
                try
                {
                    var recovered=await Send<ProfileReply>(HttpMethod.Post,"api/v1/recover",null,settings.RecoveryCode,ct).ConfigureAwait(false);
                    Save(settings with { Username=recovered.Username,PendingUsername="",CachedProfile=recovered });
                    await Fetch(ct).ConfigureAwait(false); return;
                }
                catch(LeaderboardRequestException ex) when(ex.Message=="Invalid recovery code. The saved profile was not changed.") { }
            }
            Save(settings with { PendingUsername=command.Value });
            var profile=await Register(command.Value,ct).ConfigureAwait(false);
            Save(settings with { Username=profile.Username,PendingUsername="",CachedProfile=profile });
            await SyncTotals(ct).ConfigureAwait(false);
            Publish("Profile created. Your recovery key is saved on this PC.");
        }
        else if(command.Kind=="recover")
        {
            if(!LeaderboardProtocol.ValidCode(command.Value)) throw new LeaderboardRequestException("Enter the complete LCC- recovery code, including matching letter case.");
            var profile=await Send<ProfileReply>(HttpMethod.Post,"api/v1/recover",null,command.Value,ct).ConfigureAwait(false);
            Save(settings with { RecoveryCode=command.Value,CredentialServer=BaseUri().AbsoluteUri,Username=profile.Username,PendingUsername="",CachedProfile=profile });
            await SyncTotals(ct).ConfigureAwait(false);
            Publish("Profile recovered and its code saved on this PC. Local stats were not replaced or added to online totals.");
        }
        else if(command.Kind=="refresh")
        {
            if(!LeaderboardProtocol.ValidBoard(command.Value)) return;
            board=command.Value;
            if(settings.PendingUsername.Length>0&&settings.Username.Length==0) await CompletePending(ct).ConfigureAwait(false);
            await Fetch(ct).ConfigureAwait(false);
            if(settings.Username.Length>0 && settings.CachedProfile?.Totals==LeaderboardTotals.Empty)
                await SyncTotals(ct).ConfigureAwait(false);
        }
        else if(command.Kind=="delete")
        {
            if(settings.Username.Length==0) return;
            await Send<object>(HttpMethod.Delete,"api/v1/profile",null,BoundCode(),ct).ConfigureAwait(false);
            consent=false; lock(consentLock) requests.Cancel();
            Save(new LeaderboardSettings { ServerUrl=settings.ServerUrl });
            view=new(settings,null,"Your online entry was removed. Local lap statistics are unchanged.",false);
        }
    }
    private Uri BaseUri()=>LeaderboardProtocol.ServerUri(settings.ServerUrl);
    private string BoundCode()
    {
        if(settings.CredentialServer!=BaseUri().AbsoluteUri) throw new LeaderboardRequestException("Saved credentials belong to a different server. No code was sent.");
        return settings.RecoveryCode;
    }
    private async Task CheckApi(CancellationToken ct,bool force = false)
    {
        if(checkedApi&&!force) return;
        var info=await Send<ServiceInfo>(HttpMethod.Get,"api/v1/info",null,null,ct).ConfigureAwait(false);
        if(info.ApiMajor!=1) throw new LeaderboardRequestException("This server uses an unsupported leaderboard API. Nothing was uploaded.");
        checkedApi=true;
    }
    private async Task CompletePending(CancellationToken ct)
    {
        try
        {
            var profile=await Send<ProfileReply>(HttpMethod.Post,"api/v1/recover",null,BoundCode(),ct).ConfigureAwait(false);
            Save(settings with { Username=profile.Username,PendingUsername="",CachedProfile=profile });
        }
        catch(LeaderboardRequestException ex) when(ex.Message=="Invalid recovery code. The saved profile was not changed.")
        {
            var profile=await Register(settings.PendingUsername,ct).ConfigureAwait(false);
            Save(settings with { Username=profile.Username,PendingUsername="",CachedProfile=profile });
        }
    }
    private async Task<ProfileReply> Register(string name,CancellationToken ct)
    {
        try { return await Send<ProfileReply>(HttpMethod.Post,"api/v1/register",new RegisterRequest(name),BoundCode(),ct).ConfigureAwait(false); }
        catch(LeaderboardRequestException ex) when(ex.Message=="That username is unavailable. Please choose another.")
        {
            Save(settings with { PendingUsername="" }); throw;
        }
    }
    private async Task AutomaticCycle()
    {
        activeAction="automatic";
        if(!consent||settings.RecoveryCode.Length==0||(settings.Username.Length==0&&settings.PendingUsername.Length==0))
            return;
        using var requestCancellation=RequestCancellation(); var ct=requestCancellation.Token;
        await CheckApi(ct,force:true).ConfigureAwait(false);
        if(settings.PendingUsername.Length>0&&settings.Username.Length==0) await CompletePending(ct).ConfigureAwait(false);
        if(settings.Username.Length==0) return;
        await SyncTotals(ct).ConfigureAwait(false);
    }
    private async Task SyncTotals(CancellationToken ct)
    {
        var local=await readTotals(ct).ConfigureAwait(false);
        if(!local.IsValid) throw new LeaderboardRequestException("Local totals exceed the supported range. Nothing was uploaded.");
        if(settings.CachedProfile is null||local.Exceeds(settings.CachedProfile.Totals))
        {
            var result=await Send<LeaderboardReply>(HttpMethod.Put,"api/v1/totals?board="+board,local,BoundCode(),ct).ConfigureAwait(false);
            AcceptBoard(result); Publish("Leaderboard updated. Next automatic check is on the rolling five-minute cycle.");
        }
        else await Fetch(ct).ConfigureAwait(false);
    }
    private async Task ViewCycle()
    {
        if(Volatile.Read(ref viewing)==0) return;
        if(!consent || settings.Username.Length==0) { await FetchPublic().ConfigureAwait(false); return; }
        activeAction="view";
        using var requestCancellation=RequestCancellation(); var ct=requestCancellation.Token;
        await CheckApi(ct).ConfigureAwait(false);
        await Fetch(ct).ConfigureAwait(false);
    }
    private void AcceptBoard(LeaderboardReply result)
    {
        if(result.ApiMajor!=1||result.Board!=board||result.Entries.Length>21)
            throw new LeaderboardRequestException("The server returned an unsupported leaderboard response.");
        if(result.Me is { } profile) Save(settings with { CachedProfile=profile,Username=profile.Username });
        Publish("Showing the top 20; your actual rank is appended if you are outside them.",result:result);
    }
    private async Task FetchPublic()
    {
        activeAction="public";
        var ct=stopping.Token;
        await CheckApi(ct,force:true).ConfigureAwait(false);
        var result=await Send<LeaderboardReply>(HttpMethod.Get,"api/v1/leaderboard?board="+board,null,null,ct).ConfigureAwait(false);
        if(result.Me is not null || result.Entries.Length>20 || result.Entries.Any(row=>row.IsYou))
            throw new LeaderboardRequestException("The server returned an unsupported public leaderboard response.");
        AcceptBoard(result);
        Publish("Showing the public top 20. Sharing your own totals is " + (consent ? "enabled." : "off."));
    }
    private async Task Fetch(CancellationToken ct)
    {
        var code=settings.Username.Length>0?BoundCode():null;
        var result=await Send<LeaderboardReply>(HttpMethod.Get,"api/v1/leaderboard?board="+board,null,code,ct).ConfigureAwait(false);
        AcceptBoard(result);
    }
    private async Task<T> Send<T>(HttpMethod method,string path,object? body,string? code,CancellationToken ct)
    {
        if(!consent && (method!=HttpMethod.Get || code is not null || body is not null)) throw new OperationCanceledException(ct);
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10)); ct=timeout.Token;
        using var request=new HttpRequestMessage(method,new Uri(BaseUri(),path));
        if(code is not null) request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",code);
        if(body is not null) request.Content=JsonContent.Create(body);
        using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct).ConfigureAwait(false);
        if(response.StatusCode==HttpStatusCode.Unauthorized) throw new LeaderboardRequestException("Invalid recovery code. The saved profile was not changed.",errorCode:"INVALID_CODE");
        if(response.StatusCode==HttpStatusCode.Conflict) throw new LeaderboardRequestException("That username is unavailable. Please choose another.",errorCode:"USERNAME_TAKEN");
        if(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge)
            throw new LeaderboardRequestException("The server rejected the username or totals. Local stats are unchanged.");
        if(!response.IsSuccessStatusCode) { checkedApi=false; throw new LeaderboardRequestException(LeaderboardProtocol.Unavailable,true,"SERVER_UNAVAILABLE"); }
        if(response.StatusCode==HttpStatusCode.NoContent) return default!;
        await response.Content.LoadIntoBufferAsync(32768,ct).ConfigureAwait(false);
        var bytes=await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if(bytes.Length>32768) throw new LeaderboardRequestException("The server response is too large.");
        return JsonSerializer.Deserialize<T>(bytes,new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new LeaderboardRequestException("The server returned an empty response.");
    }
    public void Dispose()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0) return;
        consent=false; stopping.Cancel(); lock(consentLock) requests.Cancel();
        commands.Writer.TryComplete(); timer.Dispose(); viewTimer.Dispose();
        try { worker.GetAwaiter().GetResult(); } catch(OperationCanceledException) { }
        if(ownsHttp) http.Dispose();
        requests.Dispose(); foreach(var retired in retiredRequests) retired.Dispose(); stopping.Dispose();
    }
}
