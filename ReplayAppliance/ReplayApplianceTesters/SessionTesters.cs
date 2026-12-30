using funscrew;
using funscrew.Clients;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;

namespace funscrewTesters
{
  // ==============================================================================================================================
  /// <summary>
  /// Shows that sessions always come to an end, and that bad data from outside can't hurt them.
  /// </summary>
  public partial class NetworkTesters
  {
    private const string GAME_NAME = "test-game";

    // --------------------------------------------------------------------------------------------------------------------------
    [Test]
    public void RecordingIsFinishedWhenPlayersVanish()
    {
      (TestContext context, SimReplayAppliance appliance, ReplaySession session) = StartRecording();

      RunApplianceOnly(context, appliance, ReplayEndpoint.IDLE_TIMEOUT - 1000);
      Assert.That(session.IsComplete, Is.False, "A short hiccup should not end the session!");

      RunApplianceOnly(context, appliance, 2000);
      AssertRecordingIsReadable(appliance, session);
    }

    // --------------------------------------------------------------------------------------------------------------------------
    [Test]
    public void RecordingIsFinishedOnShutdown()
    {
      (_, SimReplayAppliance appliance, ReplaySession session) = StartRecording();
      appliance.EndAllSessions();
      AssertRecordingIsReadable(appliance, session);
    }

    // --------------------------------------------------------------------------------------------------------------------------
    [Test]
    public void SessionIsDroppedWhenNobodyJoins()
    {
      TestContext context = CreateTestContext(GAME_NAME, "123", "Joe", "Archie");
      (var frontDoor, var appliance) = context.CreateReplayAppliance();
      ReplaySession session = frontDoor.BeginSession(context.SessionId, context.SessionOptions);
      Assert.That(File.Exists(session.Recorder.FilePath), Is.True);

      RunApplianceOnly(context, appliance, GGPOConsts.DEFAULT_JOIN_TIMEOUT + 1000);

      Assert.That(appliance.ActiveSessionCount, Is.EqualTo(0), "The session should be gone!");
      Assert.That(File.Exists(session.Recorder.FilePath), Is.False, "An empty replay should not be kept!");
    }

    // --------------------------------------------------------------------------------------------------------------------------
    [Test]
    public void JunkPacketsDoNotAffectRecording()
    {
      (TestContext context, SimReplayAppliance appliance, ReplaySession session) = StartRecording();
      var stranger = new SimUdp("9.9.9.9", 9999, context.Clock, context.MsgQueue, SIM_PING, SIM_JITTER);

      var rng = new Random(1);
      for (int i = 0; i < 500; i++)
      {
        byte[] junk = new byte[1 + rng.Next(600)];
        rng.NextBytes(junk);
        if (junk.Length > 4) { junk[4] = (byte)(i % 11); }
        stranger.Send(junk, junk.Length, appliance.UDP.Endpoint);
      }

      // A stranger that knows the session still can't take a spot, even an invalid one.
      for (byte index = 0; index < 4; index++) { SendSyncRequest(stranger, appliance, session.SessionId, index); }

      context.RunGame(500);
      Assert.That(session.IsComplete, Is.False, "The session should still be running!");
      Assert.That(session.EndpointCount, Is.EqualTo(2));

      appliance.EndAllSessions();
      AssertRecordingIsReadable(appliance, session);
    }

    // --------------------------------------------------------------------------------------------------------------------------
    [Test]
    public void BadMessageOnlyEndsItsOwnSession()
    {
      (TestContext context, SimReplayAppliance appliance, ReplaySession session) = StartRecording();
      ReplaySession other = appliance.BeginSession(session.SessionId + 1, context.SessionOptions);

      // This passes for a message from player 1, but it skips a lot of frames.
      GGPOEndpoint endpoint = session.Endpoints.First(x => x.PlayerIndex == PLAYER1_INDEX);
      var player = new SimUdp(PLAYER1_HOST, PLAYER1_PORT, context.Clock, context.MsgQueue, SIM_PING, SIM_JITTER);
      var msg = new UdpMsg(EMsgType.Input);
      var magicField = typeof(GGPOEndpoint).GetField("_remote_magic_number", BindingFlags.NonPublic | BindingFlags.Instance)!;
      msg.header.magic = (ushort)magicField.GetValue(endpoint)!;
      msg.header.sequence_number = (ushort)(endpoint._next_recv_seq + 1);
      msg.u.input.start_frame = 100000;
      msg.u.input.num_bits = 8;
      msg.u.input.disconnect_requested = true;
      Send(player, appliance, msg, msg.PacketSize());
      context.RunGame(50);

      Assert.That(session.IsComplete, Is.True, "The broken session should be over!");
      Assert.That(other.IsComplete, Is.False, "The other session should not be affected!");
      Assert.That(appliance.ActiveSessionCount, Is.EqualTo(1));
    }

    // --------------------------------------------------------------------------------------------------------------------------
    [Test]
    public void PlayerCanJoinAfterUsingAnOldSession()
    {
      TestContext context = CreateTestContext(GAME_NAME, "123", "Joe", "Archie");
      (var frontDoor, var appliance) = context.CreateReplayAppliance();

      var player = new SimUdp("5.5.5.5", 7000, context.Clock, context.MsgQueue, SIM_PING, SIM_JITTER);
      SendSyncRequest(player, appliance, 999, 0);
      RunApplianceOnly(context, appliance, 50);

      ReplaySession session = frontDoor.BeginSession(context.SessionId, context.SessionOptions);
      SendSyncRequest(player, appliance, context.SessionId, 0);
      RunApplianceOnly(context, appliance, 50);

      Assert.That(session.EndpointCount, Is.EqualTo(1), "The player should have been let in!");
    }

    // --------------------------------------------------------------------------------------------------------------------------
    [Test]
    public void FrontDoorStaysOpenAfterBadRequests()
    {
      TestContext context = CreateTestContext(GAME_NAME, "123", "Joe", "Archie");
      (_, var appliance) = context.CreateReplayAppliance();
      int port = GetFreePort();
      using var frontDoor = new SessionPrimer(new ReplayApplianceOptions() { ServicePort = port }, appliance);
      frontDoor.BeginListen();

      Assert.That(SendRaw(port, "--START--{}--END--"), Does.Contain("\"Code\":1"));
      Assert.That(SendRaw(port, "--BEGIN--not json--END--"), Does.Contain("\"Code\":1"));
      Assert.That(SendRaw(port, "--BEGIN--{\"GameName\":\"../nope\"}--END--"), Does.Contain("Invalid game name"));
      SendRaw(port, "", false);

      var requester = new SessionRequester(new SessionRequestOptions() { Host = "127.0.0.1", Port = port, GameName = GAME_NAME });
      SessionRequestResponse first = requester.RequestSession();
      SessionRequestResponse second = requester.RequestSession();

      Assert.That(first.Code, Is.EqualTo(SessionRequestResponse.CODE_OK), first.Message);
      Assert.That(second.Code, Is.EqualTo(SessionRequestResponse.CODE_OK), second.Message);
      Assert.That(second.SessionId, Is.Not.EqualTo(first.SessionId));
      Assert.That(appliance.ActiveSessionCount, Is.EqualTo(2));
      appliance.EndAllSessions();
    }

    // --------------------------------------------------------------------------------------------------------------------------
    private (TestContext, SimReplayAppliance, ReplaySession) StartRecording()
    {
      TestContext context = CreateTestContext(GAME_NAME, "123", "Joe", "Archie");
      (var frontDoor, var appliance) = context.CreateReplayAppliance();
      ReplaySession session = frontDoor.BeginSession(context.SessionId, context.SessionOptions);

      context.Player1Client.AddReplayAppliance(REPLAY_APPLIANCE_HOST, GGPOConsts.REPLAY_APPLIANCE_PORT);
      context.Player2Client.AddReplayAppliance(REPLAY_APPLIANCE_HOST, GGPOConsts.REPLAY_APPLIANCE_PORT);
      context.RunGame(4000);
      Assert.That(session.State, Is.EqualTo(EReplaySessionState.Active));
      return (context, appliance, session);
    }

    // --------------------------------------------------------------------------------------------------------------------------
    private static void AssertRecordingIsReadable(SimReplayAppliance appliance, ReplaySession session)
    {
      Assert.That(session.IsComplete, Is.True, "The session should be over!");
      Assert.That(appliance.ActiveSessionCount, Is.EqualTo(0), "The session should be gone!");

      using var file = new ReplayFile(session.Recorder.FilePath);
      Assert.That(file.FrameCount, Is.GreaterThan(100));
      Assert.That(file.GetInputs().Count(), Is.EqualTo((int)file.FrameCount));
    }

    // --------------------------------------------------------------------------------------------------------------------------
    private static void RunApplianceOnly(TestContext context, SimReplayAppliance appliance, int time)
    {
      for (int i = 0; i < time; i++)
      {
        context.Clock.AddTime(1);
        appliance.Update();
      }
    }

    // --------------------------------------------------------------------------------------------------------------------------
    private static void SendSyncRequest(SimUdp from, SimReplayAppliance appliance, ulong sessionId, byte playerIndex)
    {
      var msg = new UdpMsg(EMsgType.SyncRequest);
      msg.header.magic = 1;
      msg.u.sync_request.session_id = sessionId;
      msg.u.sync_request.player_index = playerIndex;
      Send(from, appliance, msg, msg.PacketSize());
    }

    // --------------------------------------------------------------------------------------------------------------------------
    private static void Send(SimUdp from, SimReplayAppliance appliance, UdpMsg msg, int size)
    {
      byte[] data = new byte[size];
      UdpMsg.ToBytes(msg, data, size);
      from.Send(data, size, appliance.UDP.Endpoint);
    }

    // --------------------------------------------------------------------------------------------------------------------------
    private static int GetFreePort()
    {
      var listener = new TcpListener(IPAddress.Loopback, 0);
      listener.Start();
      int port = ((IPEndPoint)listener.LocalEndpoint).Port;
      listener.Stop();
      return port;
    }

    // --------------------------------------------------------------------------------------------------------------------------
    private static string SendRaw(int port, string text, bool readReply = true)
    {
      using var client = new TcpClient();
      client.Connect("127.0.0.1", port);
      client.ReceiveTimeout = 5000;
      client.GetStream().Write(Encoding.UTF8.GetBytes(text));
      return readReply ? new StreamReader(client.GetStream()).ReadToEnd() : string.Empty;
    }
  }
}
