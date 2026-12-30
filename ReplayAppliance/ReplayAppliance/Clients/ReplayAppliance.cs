using drewCo.Tools;
using drewCo.Tools.Logging;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace funscrew.Clients;



// ==============================================================================================================================
/// <summary>
/// This is the class that will be responsible for receiving and logging input data from
/// two or more players.
/// </summary>
public class ReplayAppliance
{
  // The two clients that we expect to receive data from.  These will be the remote endpoints that we
  // then set up.
  public List<string> Errors { get; private set; } = new List<string>();

  // We will have a list of active sessions, each of which will have their own game recorder.
  private object SessionLock = new object();
  protected Dictionary<uint64_t, ReplaySession> IdToSession = new Dictionary<uint64_t, ReplaySession>();
  protected Dictionary<AddrHash, ReplaySession> AddressToSession = new Dictionary<AddrHash, ReplaySession>();
  protected List<ReplaySession> ActiveSessions = new List<ReplaySession>(0xff);
  protected List<ReplaySession> CompleteSessions = new List<ReplaySession>(0xff);

  private ReplayApplianceOptions Options = null!;

  private IClockSource Clock = null!;
  public IUdpBlaster UDP { get; private set; } = null!;

  private byte[] _ReceiveBuffer = new byte[4096];

  // OPTIONS: This is a hard value for how often we will update the sessions.
  private const milliseconds UPDATE_INTERVAL = 20;
  private long LastUpdateTime = 0;

  public bool IsWorking { get; private set; } = true;

  // --------------------------------------------------------------------------------------------------------------------------
  public ReplayAppliance(ReplayApplianceOptions ops_, IUdpBlaster udp_, IClockSource clock_)
  {
    Options = ops_;
    UDP = udp_;
    Clock = clock_;

    if (string.IsNullOrWhiteSpace(Options.ReplayDataDir))
    {
      throw new InvalidOperationException("Invalid data directory!");
    }
    FileTools.CreateDirectory(Options.ReplayDataDir);

  }

  // --------------------------------------------------------------------------------------------------------------------------
  public virtual unsafe ReplaySession BeginSession(UInt64 sessionId, SessionOptions sessOps)
  {
    Log.Info($"Starting new session with id: {sessionId}...");
    lock (SessionLock)
    {
      if (IdToSession.ContainsKey(sessionId))
      {
        throw new InvalidOperationException($"Session id: {sessionId} is already active!");
      }


      bool overwrite = sessionId == GGPOConsts.TEST_SESSION_ID;
      if (overwrite)
      {
        Log.Info($"Test Session ID: {GGPOConsts.TEST_SESSION_ID} detected!  Existing data will be overwritten!");
      }

      var gameData = new CGameData()
      {
        GameName = sessOps.GameName,
        GameVersion = sessOps.GameVersion,
        MaxPlayerCount = sessOps.MaxPlayerCount,
        TotalInputSize = sessOps.TotalInputSize
      };

      uint8_t index = 0;
      foreach (var item in sessOps.PlayerNames)
      {
        gameData.SetPlayerName(index, item);
        ++index;
      }

      string stateFilePath = GetStateFilePath(gameData.GameName, sessOps.IsRanked);

      var recorder = new GameRecorder(gameData, Options.ReplayDataDir, sessionId, stateFilePath, overwrite);


      // TODO: We can care about handling events later (maybe begingame), but the rest of these can be safely ignored!
      var callbacks = new GGPOSessionCallbacks()
      {
        on_event = NoOp_Event,
        free_buffer = NoOp_FreeBuffer,
        begin_game = NoOp_BeginGame,
        save_game_state = NoOp_SaveGame,
        load_game_state = NoOp_LoadGame,
      };

      var session = new ReplaySession(this.Clock, this.UDP, sessionId, recorder, sessOps, callbacks);
      IdToSession.Add(sessionId, session);
      ActiveSessions.Add(session);

      return session;
    }
  }

  // --------------------------------------------------------------------------------------------------------------------------
  /// <summary>
  /// HACK:
  /// I got this by doing a dir on the savestates file from fbneo.
  /// Ideally a per-game system would have an actual way to define this stuff properly.
  /// </summary>
  private static string[] RankedGameList = new[] {
    "avengrgs",
    "breakrev",
    "doubledr",
    "kof97",
    "landmakr",
    "neobombe",
    "ninjamas",
    "sfa3"
  };

  // --------------------------------------------------------------------------------------------------------------------------
  private bool HasRankedStateFile(string gameName)
  {
    // TODO: We would have some kind of lookup table or otherwise....
    bool res = RankedGameList.Contains(gameName);
    return res;
  }

  // --------------------------------------------------------------------------------------------------------------------------
  private string GetStateFilePath(string gameName, bool isRanked)
  {
    // HACK:
    // This function is making a big assumption about the state files, and how they are named.
    // Obviously this will only work for FBNEO, but we can figure out a better way in the future...
    // NOTE: There are a small handful of 'ranked' games like KOF97 that originall have both a '_fbneo' and a '_fbneo_ranked' version.
    // I have no clue what the difference is, or how we might reliably detect it...
    // Probably some kind of bullshit hard-coded lookup table?  Not really sure what to do about it long term....
    // Maybe a game distribution system can figure it out?
    if (isRanked && HasRankedStateFile(gameName))
    {
      string res = $"{gameName}_fbneo_ranked.fs";
      return res;
    }
    else
    {
      string res = $"{gameName}_fbneo.fs";
      return res;
    }
  }

  // --------------------------------------------------------------------------------------------------------------------------
  public void Update()
  {
    // FIX: This is going to create garbage....
    EndPoint ep = new IPEndPoint(IPAddress.Any, 0);//  default!;

    while (IsWorking)
    {
      // NOTE: This waits for data, so don't hold the lock or new sessions can't start.
      int received = ReceivePacket(ref ep);
      if (received == 0)
      {
        break;
      }

      lock (SessionLock)
      {
        if (received > 0) { HandlePacket(received, (IPEndPoint)ep); }

        // Here we want to run updates after a certain amount of time.....
        UpdateSessions();
      }
    }

    lock (SessionLock)
    {
      UpdateSessions();
    }
  }

  // --------------------------------------------------------------------------------------------------------------------------
  /// <returns>The size of the packet, zero if there is nothing to read, or -1 if the packet can't be used.</returns>
  private int ReceivePacket(ref EndPoint from)
  {
    try
    {
      return UDP.Receive(_ReceiveBuffer, ref from);
    }
    catch (SocketException ex)
    {
      ReportDroppedPacket(ex.Message);
      return -1;
    }
  }

  // --------------------------------------------------------------------------------------------------------------------------
  /// <summary>
  /// Anyone can send us anything, so a bad packet may never affect more than the session that it belongs to.
  /// </summary>
  private void HandlePacket(int received, IPEndPoint from)
  {
    UdpMsg msg = new UdpMsg();
    UdpMsg.FromBytes(_ReceiveBuffer, ref msg, received);
    if (!msg.IsComplete(received))
    {
      ReportDroppedPacket("malformed");
      return;
    }

    ReplaySession? sess = FindSession(ref msg, from);
    if (sess == null)
    {
      ReportDroppedPacket("no session");
      return;
    }

    try
    {
      sess.DeliverMessage(ref msg, received, from);
    }
    catch (Exception ex)
    {
      Log.Error($"Session: {sess.SessionId} was ended by a bad message: {ex.Message}");
      sess.End(ECompletionReason.Error);
      EndSession(sess);
    }
  }

  // --------------------------------------------------------------------------------------------------------------------------
  private const milliseconds DROPPED_REPORT_INTERVAL = 60000;
  private int DroppedPackets = 0;
  private long LastDroppedReport = -DROPPED_REPORT_INTERVAL;

  /// <summary>
  /// One line per packet would let anyone fill up the disk.
  /// </summary>
  private void ReportDroppedPacket(string reason)
  {
    ++DroppedPackets;

    long now = this.Clock.CurTime;
    if (now - LastDroppedReport < DROPPED_REPORT_INTERVAL) { return; }

    Log.Warning($"Dropped {DroppedPackets} packet(s) since the last report.  Latest reason: {reason}");
    DroppedPackets = 0;
    LastDroppedReport = now;
  }

  // --------------------------------------------------------------------------------------------------------------------------
  private void UpdateSessions()
  {
    // Log.Info("running updates on active sessions....");
    if (ActiveSessions.Count == 0) { return; }

    var now = this.Clock.CurTime;
    var elapsed = now - LastUpdateTime;
    if (elapsed >= UPDATE_INTERVAL)
    {
      // Update all sessions:
      // NOTE:  If we have a lot of sessions, we might get better perf by have some kind of
      // 'last updated' timestamp + 'force update every x. ms' type of deal.
      int len = ActiveSessions.Count;
      for (int i = 0; i < len; i++)
      {
        var sess = ActiveSessions[i];
        try
        {
          sess.DoPoll();
        }
        catch (Exception ex)
        {
          Log.Error($"Session: {sess.SessionId} was ended by an error: {ex.Message}");
          sess.End(ECompletionReason.Error);
        }

        if (sess.IsComplete) { CompleteSessions.Add(sess); }
      }
      CleanupCompleteSessions();

      LastUpdateTime = now;
    }
  }

  // --------------------------------------------------------------------------------------------------------------------------
  /// <summary>
  /// Finish all of the recordings and tell the players that we are leaving.
  /// </summary>
  public void EndAllSessions()
  {
    lock (SessionLock)
    {
      foreach (var sess in ActiveSessions.ToArray())
      {
        sess.End(ECompletionReason.NormalDisconnect);
        EndSession(sess);
      }
    }
  }

  // --------------------------------------------------------------------------------------------------------------------------
  private void CleanupCompleteSessions()
  {
    lock (SessionLock)
    {
      int len = CompleteSessions.Count;
      for (int i = 0; i < len; i++)
      {
        var sess = CompleteSessions[i];
        EndSession(sess);
      }

      CompleteSessions.Clear();
    }
  }

  // --------------------------------------------------------------------------------------------------------------------------
  protected virtual void EndSession(ReplaySession sess)
  {
    Log.Info($"Session: {sess.SessionId} is complete and will be removed!");

    Debug.Assert(ActiveSessions.Contains(sess));
    Debug.Assert(IdToSession.ContainsKey(sess.SessionId));

    ActiveSessions.Remove(sess);
    IdToSession.Remove(sess.SessionId);

    int epCount = sess.EndpointCount;
    for (int j = 0; j < epCount; j++)
    {
      var hash = sess.Endpoints[j].AddressHash;
      Debug.Assert(AddressToSession.ContainsKey(hash));

      AddressToSession.Remove(hash);
    }
  }

  // --------------------------------------------------------------------------------------------------------------------------
  private object WorkLock = new object();
  public void EndWork()
  {
    IsWorking = false;
  }

  // --------------------------------------------------------------------------------------------------------------------------
  // NOTE: This should only be used in production.  Not suitable for test code....
  public Task BeginWork()
  {
    var res = Task.Factory.StartNew(() =>
    {
      Log.Info("Starting ReplayAppliance update loop.");

      while (IsWorking)
      {
        try
        {
          this.Update();
        }
        catch (Exception ex)
        {
          Log.Exception(ex);
          Thread.Sleep(UPDATE_INTERVAL);
        }
      }

      EndAllSessions();
    });

    return res;
  }

  // --------------------------------------------------------------------------------------------------------------------------
  private ReplaySession? FindSession(ref UdpMsg msg, IPEndPoint receivedFrom)
  {
    // NOTE: This is going to make garbage.... lame!
    // SocketAddress ipa = receivedFrom.Serialize();
    AddrHash hashedAddr = IUdpBlaster.GetAddrHash(receivedFrom);

    if (AddressToSession.TryGetValue(hashedAddr, out ReplaySession? sess)) { return sess; }

    // Players have to introduce themselves with a sync request first.
    // NOTE: Unknown addresses are not blacklisted.  They can be from players that are late or whose session just ended,
    // and their next match will probably come from the same address.
    if (msg.header.type != EMsgType.SyncRequest) { return null; }

    ref SyncRequest request = ref msg.u.sync_request;
    if (!IdToSession.TryGetValue(request.session_id, out sess) || !sess.HasSpotFor(request.player_index)) { return null; }

    AddReplayEndpoint(sess, receivedFrom, msg);
    AddressToSession.Add(hashedAddr, sess);
    return sess;
  }


  // --------------------------------------------------------------------------------------------------------------------------
  private GGPOEndpoint AddReplayEndpoint(ReplaySession replaySesh, IPEndPoint from, UdpMsg msg)
  {
    var playerIndex = msg.u.sync_request.player_index;

    Log.Info($"Adding replay endpoint for player index: {playerIndex}!");

    var ops = new GGPOEndpointOptions()
    {
      Delay = 0,
      IsLocal = false,
      PlayerIndex = playerIndex, // GGPOConsts.REPLAY_APPLIANCE_PLAYER_INDEX,
      PlayerName = "REPLAY_APP",
      RemoteHost = from.Address.ToString(),
      RemotePort = from.Port,
      Runahead = 0,
      IsReplayClient = true,
      TestOptions = new TestOptions(),
      SessionId = replaySesh.SessionId
    };

    // NOTE: We may not want to send out the sync request immediately on these endpoints?
    // Nah -> it should be OK that they bounce around.....
    var connectStatus = new ConnectStatus[GGPOConsts.MAX_PLAYERS];
    var res = new ReplayEndpoint(replaySesh, ops, connectStatus);
    res.AddressHash = IUdpBlaster.GetAddrHash(from);

    replaySesh.AddConnection(res);

    Log.Info($"A remote endpoint for session: {replaySesh.SessionId} was added...");

    return res;
  }


  #region Callback Event Handlers

  // --------------------------------------------------------------------------------------------------------------------------
  private unsafe bool NoOp_LoadGame(byte** buffer, int len)
  {
    Log.Debug("ggpo callback: loadgame");
    return true;
  }

  // --------------------------------------------------------------------------------------------------------------------------
  private unsafe bool NoOp_SaveGame(byte** buffer, int* len, int* checksum, int frame)
  {
    Log.Debug("ggpo callback: savegame");
    return true;
  }

  // --------------------------------------------------------------------------------------------------------------------------
  private bool NoOp_Event(ref GGPOEvent arg)
  {
    // Log.Debug("ggpo callback: event");
    return true;
  }

  // --------------------------------------------------------------------------------------------------------------------------
  private void NoOp_BeginGame(string gameName)
  {
    Log.Debug("ggpo callback: begingame");
  }

  // --------------------------------------------------------------------------------------------------------------------------
  private unsafe bool NoOp_FreeBuffer(byte* arg)
  {
    Log.Debug("ggpo callback: freebuffer");
    return true;
  }

  #endregion

}



