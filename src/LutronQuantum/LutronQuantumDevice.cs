using System;
using System.Collections.Generic;
using System.Linq;
using Crestron.SimplSharp;
using Crestron.SimplSharpPro.DeviceSupport;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PepperDash.Core;
using PepperDash.Essentials.Core;
using PepperDash.Essentials.Core.Bridges;
using PepperDash.Essentials.Core.Config;
using PepperDash.Essentials.Core.Queues;
using PepperDash.Essentials.Core.Lighting;
using LightingBase = PepperDash.Essentials.Devices.Common.Lighting.LightingBase;

namespace LutronQuantum
{
	public class LutronQuantumDevice : LightingBase
	{
		private readonly DeviceConfig _deviceConfig;

		private readonly IBasicCommunication _comms;
		private readonly ISocketStatus _socket;
		private readonly GenericCommunicationMonitor _commsMonitor;
		private readonly GenericQueue _commsRxQueue;

		private const string CommsDelimiter = "\r\n";
		private readonly bool _commsIsRs232;

		private const string CommsSet = "#";
		private const string CommsGet = "?";

		private CTimer _subscribeAfterLogin;

		// Login backoff: the NWK re-prompts "login:" after a rejected login and locks Telnet
		// logins for 15 minutes after repeated failures. Answering every prompt makes the plugin
		// retry hundreds of times per second and keeps the processor locked indefinitely, so the
		// login is sent once per connection and a rejection disconnects and waits.
		private const long DefaultLoginFailureBackoffMs = 120000;
		private const long DefaultLoginLockoutBackoffMs = 960000;
		private readonly long _loginFailureBackoffMs;
		private readonly long _loginLockoutBackoffMs;
		private readonly object _loginLock = new object();
		private bool _loginSentThisConnection;
		// set once the processor confirms the login; until then only login text is sent, because
		// the NWK reads any line sent at the login prompt (such as a poll) as a login attempt
		private bool _loggedIn;
		private bool _inLoginBackoff;
		private bool _loginBackoffIsLockout;
		private CTimer _loginBackoffTimer;

		public StatusMonitorBase CommunicationMonitor { get { return _commsMonitor; } }
		public BoolFeedback OnlineFeedback { get; private set; }
		public IntFeedback CommunicationMonitorFeedback { get; private set; }
		public IntFeedback SocketStatusFeedback { get; private set; }

		public string IntegrationId;
		public string ShadeGroup1Id;
		public string ShadeGroup2Id;

		public string Username;
		public string Password;

		private readonly bool _useDeviceCommands;

		public Dictionary<string, ILutronDevice> LutronDevices = new Dictionary<string, ILutronDevice>();

		public LutronQuantumDevice(DeviceConfig deviceConfig, LutronQuantumPropertiesConfig propsConfig, IBasicCommunication comms, bool useDeviceCommands = false)
			: base(deviceConfig.Key, deviceConfig.Name)
		{
			_deviceConfig = deviceConfig;

			//Debug.Console(TraceLevel, this, "Constructing new {0} instance", _deviceConfig.Name);

			ResetDebugLevels();

			IntegrationId = propsConfig.IntegrationId;
			ShadeGroup1Id = propsConfig.ShadeGroup1Id;
			ShadeGroup2Id = propsConfig.ShadeGroup2Id;
			_useDeviceCommands = useDeviceCommands;

			Username = string.IsNullOrEmpty(propsConfig.Username) 
				? propsConfig.Control.TcpSshProperties.Username 
				: propsConfig.Username;

			Password = string.IsNullOrEmpty(propsConfig.Password)
				? propsConfig.Control.TcpSshProperties.Password
				: propsConfig.Password;

			if (LightingScenes == null) LightingScenes = new List<LightingScene>();
			LightingScenes = propsConfig.Scenes;

			_comms = comms;
			_commsIsRs232 = propsConfig.Control.Method == eControlMethod.Com;

			var pollTime = propsConfig.PollTimeMs ?? 60000;
			var warningTimeoutMs = propsConfig.WarningTimeoutMs ?? 180000;
			var errorTimeoutMs = propsConfig.ErrorTimeoutMs ?? 300000;

			_loginFailureBackoffMs = propsConfig.LoginFailureBackoffMs ?? DefaultLoginFailureBackoffMs;
			_loginLockoutBackoffMs = propsConfig.LoginLockoutBackoffMs ?? DefaultLoginLockoutBackoffMs;

			_commsMonitor = new GenericCommunicationMonitor(this, _comms, pollTime, warningTimeoutMs, errorTimeoutMs, Poll);
			_commsMonitor.StatusChange += OnCommunicationMonitorStatusChange;
			_commsRxQueue = new GenericQueue(deviceConfig.Key + "-queue");

			OnlineFeedback = _commsMonitor.IsOnlineFeedback;
			CommunicationMonitorFeedback = new IntFeedback("CommunicationMonitorFeedback", () => (int)_commsMonitor.Status);

			// needed to check for username/password prompts
			_comms.TextReceived += OnTextReceived;

			var commsGather = new CommunicationGather(_comms, CommsDelimiter);
			commsGather.LineReceived += OnLineRecieved;

			_socket = _comms as ISocketStatus;
			if (_socket != null)
			{
				_socket.ConnectionChange += OnSocketConnectionChange;
				SocketStatusFeedback = new IntFeedback("SocketStatusFeedback", () => (int)_socket.ClientStatus);
			}

			//Debug.Console(TraceLevel, this, "Constructing new {0} instance complete", _deviceConfig.Name);
			//Debug.Console(TraceLevel, new string('*', 80));
			//Debug.Console(TraceLevel, new string('*', 80));
		}

		/// <summary>
		/// Initialize
		/// </summary>
		public override void Initialize()
		{
			_comms.Connect();
			_commsMonitor.StatusChange += (sender, args) => Debug.LogDebug(this, "Communication monitor state: {0}; message: {1}",
				args.Status, args.Message);
			_commsMonitor.Start();

			if (_commsIsRs232) SubscribeToFeedback();

			base.Initialize();
		}

		private void OnCommunicationMonitorStatusChange(object sender, MonitorStatusChangeEventArgs args)
		{
			Debug.LogDebug(this, "Communication Status: ({0}) {1}, {2}", args.Status, args.Status.ToString(), args.Message);
		}

		private void OnSocketConnectionChange(object sender, GenericSocketStatusChageEventArgs args)
		{
			Debug.LogDebug(this,  "Socket Status: ({0}) {1}",
						args.Client.ClientStatus, args.Client.ClientStatus.ToString());

			// each new connection gets exactly one login attempt; clear the flag when the
			// connection closes so it is already reset before the next login prompt arrives
			if (!args.Client.IsConnected)
			{
				lock (_loginLock)
				{
					_loginSentThisConnection = false;
					_loggedIn = false;
				}
			}

			//var telnetNegotation = new byte[] { 0xFF, 0xFE, 0x01, 0xFF, 0xFE, 0x21, 0xFF, 0xFC, 0x01, 0xFF, 0xFC, 0x03 };
			//if (args.Client.IsConnected)
			//{
			//	args.Client.SendBytes(telnetNegotation);
			//}
		}

		#region Overrides of EssentialsBridgeableDevice

		/// <summary>
		/// Links the plugin device to the EISC bridge
		/// </summary>
		/// <param name="trilist"></param>
		/// <param name="joinStart"></param>
		/// <param name="joinMapKey"></param>
		/// <param name="bridge"></param>
		public override void LinkToApi(BasicTriList trilist, uint joinStart, string joinMapKey, EiscApiAdvanced bridge)
		{
			var joinMap = new LutronQuantumBridgeJoinMap(joinStart);

			// This adds the join map to the collection on the bridge
			if (bridge != null)
			{
				bridge.AddJoinMap(Key, joinMap);
			}

			var customJoins = JoinMapHelper.TryGetJoinMapAdvancedForDevice(joinMapKey);
			if (customJoins != null)
			{
				joinMap.SetCustomJoinData(customJoins);
			}

			LinkLightingToApi(this, trilist, joinMap);

			LinkLutronQuantumToApi(trilist, joinMap);
		}

		/// <summary>
		/// Links the plugin device specific features to the EISC bridge
		/// </summary>
		/// <param name="trilist"></param>
		/// <param name="joinMap"></param>
		protected void LinkLutronQuantumToApi(BasicTriList trilist, LutronQuantumBridgeJoinMap joinMap)
		{
			//Debug.Console(TraceLevel, "Linking to Trilist '{0}'", trilist.ID.ToString("X"));
			//Debug.Console(TraceLevel, "Linking to Bridge Type {0}", GetType().Name);

			// link joins to bridge
			trilist.SetString(joinMap.DeviceName.JoinNumber, Name);

			OnlineFeedback.LinkInputSig(trilist.BooleanInput[joinMap.IsOnline.JoinNumber]);
			CommunicationMonitorFeedback.LinkInputSig(trilist.UShortInput[joinMap.CommunicationMonitorStatus.JoinNumber]);
			if (SocketStatusFeedback != null)
				SocketStatusFeedback.LinkInputSig(trilist.UShortInput[joinMap.SocketStatus.JoinNumber]);

			OnlineFeedback.FireUpdate();
			CommunicationMonitorFeedback.FireUpdate();
			if (SocketStatusFeedback != null)
				SocketStatusFeedback.FireUpdate();

			trilist.OnlineStatusChange += (sender, args) =>
			{
				if (!args.DeviceOnLine) return;

				trilist.SetString(joinMap.DeviceName.JoinNumber, Name);

				OnlineFeedback.FireUpdate();
				CommunicationMonitorFeedback.FireUpdate();
				if (SocketStatusFeedback != null)
					SocketStatusFeedback.FireUpdate();
			};

			trilist.SetStringSigAction(joinMap.IntegrationIdSet.JoinNumber, SetIntegrationId);
			trilist.SetStringSigAction(joinMap.ShadeGroup1IdSet.JoinNumber, SetShadeGroup1Id);
			trilist.SetStringSigAction(joinMap.ShadeGroup2IdSet.JoinNumber, SetShadeGroup2Id);
			trilist.SetStringSigAction(joinMap.Commands.JoinNumber, SendText);

			// raise
			trilist.SetBoolSigAction(joinMap.Raise.JoinNumber, b =>
			{
				if (b)
					MasterRaise();
				else
					MasterRaiseLowerStop();
			});

			// lower
			trilist.SetBoolSigAction(joinMap.Lower.JoinNumber, b =>
			{
				if (b)
					MasterLower();
				else
					MasterRaiseLowerStop();
			});

			// shade group 1 raise, lower
			trilist.SetSigTrueAction(joinMap.ShadeGroup1Raise.JoinNumber, () => ShadeGroupRaise(ShadeGroup1Id));
			trilist.SetSigTrueAction(joinMap.ShadeGroup1Lower.JoinNumber, () => ShadeGroupLower(ShadeGroup1Id));

			// shade group 2 raise, lower
			trilist.SetSigTrueAction(joinMap.ShadeGroup2Raise.JoinNumber, () => ShadeGroupRaise(ShadeGroup2Id));
			trilist.SetSigTrueAction(joinMap.ShadeGroup2Lower.JoinNumber, () => ShadeGroupLower(ShadeGroup2Id));
		}

		#endregion

		// handles login prompts
		private void OnTextReceived(object sender, GenericCommMethodReceiveTextArgs args)
		{
			if (args == null || string.IsNullOrEmpty(args.Text))
			{
				Debug.LogDebug(this, "OnTextReceived args is null or args.Text is null or empty");
				return;
			}

			try
			{
				var text = args.Text.ToLower();

				// Rejections are checked before the "login:" prompt, because the NWK sends the
				// rejection and the next prompt together ("failed login\r\nLogin Locked for 15 Mins\r\nlogin:").
				if (text.Contains("login locked"))
				{
					HandleLoginRejected(true, "Login Locked");
				}
				else if (text.Contains("failed login") || text.Contains("bad login") || text.Contains("connection in use"))
				{
					HandleLoginRejected(false, text.Contains("connection in use") ? "connection in use" : "failed login");
				}
				else if (text.Contains("connection established") || text.Contains("qnet>"))
				{
					HandleLoginSucceeded();
				}
				else if (text.Contains("login:"))
				{
					HandleLoginPrompt();
				}
				else if (text.Contains("password:"))
				{
					SendLoginText(Password);
					_subscribeAfterLogin = new CTimer(x => SubscribeToFeedback(), null, 5000);
				}
				else if (args.Text.ToLower().Contains("enable passphrase"))
				{
					SendLoginText("no");
				}
				else if (args.Text.ToLower().Contains("access granted"))
				{
					if (_subscribeAfterLogin != null)
					{
						_subscribeAfterLogin.Stop();
					}
					SubscribeToFeedback();
				}

			}
			catch (Exception ex)
			{
				Debug.LogDebug(this,  "OnTextReceived Exception Message: {0}", ex.Message);
				Debug.LogVerbose( this,  "OnTextReceived Exception Stack Trace: {0}", ex.StackTrace);
				if (ex.InnerException != null) Debug.LogDebug(this,  "OnTextReceived Inner Exception: '{0}'", ex.InnerException);
			}
		}

		// Sends the username once per connection. A repeated prompt on the same connection means
		// the previous login was rejected, so it is treated as a failure instead of answered again.
		private void HandleLoginPrompt()
		{
			// RS232 has no connection to drop or retry, so keep the original behavior there
			if (_socket == null)
			{
				SendLoginText(Username);
				return;
			}

			bool repeatPrompt;
			bool sessionReset = false;
			lock (_loginLock)
			{
				if (_inLoginBackoff)
				{
					Debug.LogDebug(this, "Ignoring login prompt during login backoff");
					return;
				}

				// a prompt on a session that was logged in means the processor reset the session
				// (for example another "nwk" login replaced it): log in again instead of treating
				// it as a rejection
				if (_loggedIn)
				{
					_loggedIn = false;
					_loginSentThisConnection = false;
					sessionReset = true;
				}

				repeatPrompt = _loginSentThisConnection;
				_loginSentThisConnection = true;
			}

			if (sessionReset)
				Debug.LogInformation(this, "Processor asked for a login on an open session; logging in again");

			if (repeatPrompt)
			{
				HandleLoginRejected(false, "login prompt repeated");
				return;
			}

			SendLoginText(Username);
		}

		// Called when the processor confirms the login ("connection established", or a QNET> prompt).
		// Subscribing marks the session logged in, sends the monitoring subscriptions and polls, so
		// scene feedback is current straight away instead of after the next poll interval.
		private void HandleLoginSucceeded()
		{
			lock (_loginLock)
			{
				if (_loggedIn)
					return;
			}

			if (_subscribeAfterLogin != null)
				_subscribeAfterLogin.Stop();

			Debug.LogInformation(this, "Logged in to processor; subscribing to feedback");
			SubscribeToFeedback();
		}

		// Disconnects and waits before reconnecting, so a rejected login cannot be retried
		// in a loop that keeps the processor's login lock active.
		private void HandleLoginRejected(bool locked, string reason)
		{
			if (_socket == null)
			{
				Debug.LogWarning(this, "Login rejected by processor ({0}); check the integration login", reason);
				return;
			}

			long backoffMs;
			bool alreadyDisconnecting;
			lock (_loginLock)
			{
				// A backoff is already running. The only change allowed is upgrading a short
				// failure backoff to the lockout backoff, because "failed login" and "Login Locked"
				// can arrive in separate reads.
				if (_inLoginBackoff && (!locked || _loginBackoffIsLockout))
					return;

				alreadyDisconnecting = _inLoginBackoff;
				_inLoginBackoff = true;
				_loggedIn = false;
				_loginBackoffIsLockout = locked;
				backoffMs = locked ? _loginLockoutBackoffMs : _loginFailureBackoffMs;

				StopLoginBackoffTimer();
				_loginBackoffTimer = new CTimer(o => EndLoginBackoff(), null, backoffMs);
			}

			Debug.LogWarning(this,
				"Login rejected by processor ({0}); check the integration login. Disconnecting and retrying in {1} s",
				reason, backoffMs / 1000);

			if (alreadyDisconnecting)
				return;

			if (_subscribeAfterLogin != null)
				_subscribeAfterLogin.Stop();

			// Disconnect() also stops the client's own auto-reconnect until Connect() is called again.
			// Run it off the receive thread that delivered this text.
			CrestronInvoke.BeginInvoke(o => _comms.Disconnect());
		}

		private void StopLoginBackoffTimer()
		{
			if (_loginBackoffTimer == null)
				return;

			_loginBackoffTimer.Stop();
			_loginBackoffTimer.Dispose();
			_loginBackoffTimer = null;
		}

		private void EndLoginBackoff()
		{
			lock (_loginLock)
			{
				_inLoginBackoff = false;
				_loginBackoffIsLockout = false;
				_loginSentThisConnection = false;
				_loggedIn = false;
			}

			Debug.LogInformation(this, "Login backoff ended; reconnecting");
			_comms.Connect();
		}

		/// <summary>
		/// Ends a login backoff early and reconnects, for use after the login has been corrected.
		/// A processor that reported "Login Locked" stays locked until its 15 minutes expire.
		/// </summary>
		/// <example>
		/// devjson:1 {"deviceKey":"{deviceKey}", "methodName":"ClearLoginBackoff", "params":[]}
		/// </example>
		public void ClearLoginBackoff()
		{
			lock (_loginLock)
			{
				StopLoginBackoffTimer();
			}

			EndLoginBackoff();
		}

		// commonly used with ASCII based API's with a defined delimiter				
		private void OnLineRecieved(object sender, GenericCommMethodReceiveTextArgs args)
		{
			if (args == null || string.IsNullOrEmpty(args.Text))
			{
				Debug.LogDebug(this, "OnLineRecieved args is null or args.Text is null or empty");
				return;
			}

			try
			{
				Debug.LogDebug(this, "OnLineRecieved args.Text: {0}", args.Text);

				_commsRxQueue.Enqueue(args.Text.ToLower().Contains("~error")
					? new ProcessStringMessage(args.Text, ProcessError)
					: new ProcessStringMessage(args.Text, ProcessResponse));
			}
			catch (Exception ex)
			{
				Debug.LogDebug(this,  "OnLineRecieved Exception Message: {0}", ex.Message);
				Debug.LogVerbose( this,  "OnLineRecieved Exception Stack Trace: {0}", ex.StackTrace);
				if (ex.InnerException != null) Debug.LogDebug(this,  "OnLineRecieved Inner Exception: '{0}'", ex.InnerException);
			}
		}

		private void ProcessError(string error)
		{
			if (!error.Contains(',')) return;

			var data = error.Split(',');
			if (data == null) return;

			// (pdf pg.13) ~ERROR,{error_number} 
			//	- 1 = parameter count mismatch
			//	- 2 = object does not exist
			//	- 3 = invalid action number
			//	- 4 = parameter data out of range
			//	- 5 = parameter data malformed
			//	- 6 = unsupported command			
			var errNumber = Int32.Parse(data[1]);
			var errMessage = string.Empty;

			switch (errNumber)
			{
				case 1:
					{
						errMessage = "parameter count mismatch";
						break;
					}
				case 2:
					{
						errMessage = "object does not exist";
						break;
					}
				case 3:
					{
						errMessage = "invalid action number";
						break;
					}
				case 4:
					{
						errMessage = "parameter data out of range";
						break;
					}
				case 5:
					{
						errMessage = "parameter data malformed";
						break;
					}
				case 6:
					{
						errMessage = "unsupported command";
						break;
					}
			}

			Debug.LogDebug(this, "Integration Error[{0}]: {1}", errNumber, errMessage);
		}

		private void ProcessResponse(string response)
		{
			if (string.IsNullOrEmpty(response))
			{
				Debug.LogVerbose( this, "ProcessResponse: response '{0}' is null or empty", response);
				return;
			}

			try
			{
				if (!response.Contains(',')) return;

				var data = response.Split(',');
				if (data == null) return;

				var command = data[0];
				switch (command.ToLower())
				{
					// (pdf pg.41) ~AREA,{integrationId},{action_number},{parameters}
					case "~area":
						{
							var id = data[1];

							if (id != IntegrationId)
							{
								Debug.LogVerbose( this, "Response is not for correct Integration ID");
								return;
							}

							var action = Int32.Parse(data[2]);
							if (action == (int)ELutronAction.Scene)
							{
								var scene = data[3];
								CurrentLightingScene = LightingScenes.FirstOrDefault(s => s.ID.Equals(scene));
								OnLightingSceneChange();
							}

							break;
						}
					// (pdf pg.161) ~DEVICE,{integrationId},{componentNumber},{action_number},{parameters}
					case "~device":
						{
							var id = data[1];

							// when operating in device-command mode, handle scene feedback for our own integration ID
							if (_useDeviceCommands && id == IntegrationId)
							{
								if (data.Length >= 4 && Int32.Parse(data[3]) == (int)ELutronAction.Scene)
								{
									// component number (data[2]) identifies which scene/button was activated
									var sceneId = data[2];
									CurrentLightingScene = LightingScenes.FirstOrDefault(s => s.ID.Equals(sceneId));
									OnLightingSceneChange();
								}
								break;
							}

							ILutronDevice device;
							if (LutronDevices.TryGetValue(id, out device))
							{
								Debug.LogVerbose( this, "Passing '{1}' to ID-'{0}'", id, data);
								device.ProcessResponse(data);
								return;
							}

							Debug.LogVerbose( this, "Failed to find device with ID-'{0}'", id);

							break;
						}
				}
			}
			catch (Exception ex)
			{
				Debug.LogDebug(this,  "ProcessResponse Exception Message: {0}", ex.Message);
				Debug.LogVerbose( this,  "ProcessResponse Exception Stack Trace: {0}", ex.StackTrace);
				if (ex.InnerException != null) Debug.LogDebug(this,  "ProcessResponse Inner Exception: '{0}'", ex.InnerException);
			}
		}

		/// <summary>
		/// Sends text to the device plugin comms
		/// </summary>
		/// <example>
		/// devjson:1 {"deviceKey":"{deviceKey}", "methodName":"SendText", "params":["text"]}
		/// </example>       
		public void SendText(string text)
		{
			if (string.IsNullOrEmpty(text)) return;

			// On a Telnet connection nothing but the login may be sent before the processor confirms
			// it: the NWK reads any line at the login prompt (a poll, a scene command) as a login attempt.
			if (_socket != null && !_loggedIn)
			{
				Debug.LogDebug(this, "Not logged in yet; not sending '{0}'", text);
				return;
			}

			SendRaw(text);
		}

		// Sends login text (username, password, passphrase answer), which must go out before the
		// session is logged in.
		private void SendLoginText(string text)
		{
			if (string.IsNullOrEmpty(text)) return;

			SendRaw(text);
		}

		private void SendRaw(string text)
		{
			Debug.LogVerbose( this, "SendText: '{0}'", text);

			var cmd = string.IsNullOrEmpty(CommsDelimiter)
				? string.Format("{0}", text)
				: string.Format("{0}{1}", text, CommsDelimiter);

			_comms.SendText(cmd);
		}

		/// <summary>
		/// Subscribes to feedback and polls the current scene
		/// </summary>
		/// <remarks>
		/// Called once the processor accepts commands: on "connection established" (or QNET> prompt),
		/// on "access granted", on the timer armed after the password is sent, and at startup for RS232.
		/// Marks the session logged in, so commands are sent from here on.
		/// </remarks>
		public void SubscribeToFeedback()
		{
			lock (_loginLock)
			{
				_loggedIn = true;
			}

			Debug.LogDebug(this, "Sending monitoring subscriptions");

			SendText("#MONITORING,6,1");
			SendText("#MONITORING,8,1");
			SendText("#MONITORING,5,2");

			foreach (var device in LutronDevices.Values)
			{
				device.DeviceInitialize();
			}

			// the communication monitor's first poll went out (and was held back) before the login
			// finished, so take a reading now that the processor is listening
			Poll();
		}

		/// <summary>
		/// Polls the device scene status for the configured zone ID
		/// </summary>
		/// <example>
		/// devjson:1 {"deviceKey":"{deviceKey}", "methodName":"Poll", "params":[]}
		/// </example>
		public void Poll()
		{
			if (string.IsNullOrEmpty(IntegrationId))
			{
				Debug.LogDebug(this,  "SelectScene: Integration ID ('{0}') is null or empty, verify configuration", IntegrationId);
				return;
			}

			// query scene — always via AREA since raise/lower/stop have no per-scene component
			var cmd = string.Format("{0}AREA,{1},{2}", CommsGet, IntegrationId, (int)ELutronAction.Scene);
			SendText(cmd);
		}

		/// <summary>
		/// Scene select
		/// </summary>
		/// <example>
		/// devjson:1 {"deviceKey":"{deviceKey}", "methodName":"SelectScene", "params":[{LightingScene scene}]}
		/// </example>
		public override void SelectScene(LightingScene scene)
		{
			if (scene == null) return;

			if (string.IsNullOrEmpty(IntegrationId))
			{
				Debug.LogDebug(this,  "SelectScene: Integration ID ('{0}') is null or empty, verify configuration'", IntegrationId);
				return;
			}

			// #DEVICE uses scene.ID as the component number; send press then release
			if (_useDeviceCommands)
			{
				SendText(string.Format("{0}DEVICE,{1},{2},3", CommsSet, IntegrationId, scene.ID));
				SendText(string.Format("{0}DEVICE,{1},{2},4", CommsSet, IntegrationId, scene.ID));
			}
			else
			{
				SendText(string.Format("{0}AREA,{1},{2},{3}", CommsSet, IntegrationId, (int)ELutronAction.Scene, scene.ID));
			}
		}

		/// <summary>
		/// Begins raising the lights in the area
		/// </summary>
		public void MasterRaise()
		{
			var cmd = string.Format("{0}AREA,{1},{2}", CommsSet, IntegrationId, (int)ELutronAction.Raise);
			SendText(cmd);
		}

		/// <summary>
		/// Begins lowering the lights in the area
		/// </summary>
		public void MasterLower()
		{
			var cmd = string.Format("{0}AREA,{1},{2}", CommsSet, IntegrationId, (int)ELutronAction.Lower);
			SendText(cmd);
		}

		/// <summary>
		/// Stops the current raise/lower action
		/// </summary>
		public void MasterRaiseLowerStop()
		{
			var cmd = string.Format("{0}AREA,{1},{2}", CommsSet, IntegrationId, (int)ELutronAction.Stop);
			SendText(cmd);
		}

		/// <summary>
		/// Begins raising the shades in the group
		/// </summary>
		public void ShadeGroupRaise(string id)
		{
			var cmd = string.Format("{0}SHADEGRP,{1},{2}", CommsSet, id, (int)ELutronAction.Raise);
			SendText(cmd);
		}

		/// <summary>
		/// Begins lowering the shades in the group
		/// </summary>
		public void ShadeGroupLower(string id)
		{
			var cmd = string.Format("{0}SHADEGRP,{1},{2}", CommsSet, id, (int)ELutronAction.Lower);
			SendText(cmd);
		}

		/// <summary>
		/// Sets the recieved integration id
		/// </summary>
		/// <param name="id"></param>
		public void SetIntegrationId(string id)
		{
			if (String.IsNullOrEmpty(id))
				return;

			var props = _deviceConfig.Properties as JObject;
			if (props == null)
			{
				Debug.LogVerbose(this, "SetIntegrationId: Properties is not a JObject, unable to save new ID");
				return;
			}

			if (props.Value<string>("integrationId") == id)
				return;

			props["integrationId"] = id;
			IntegrationId = id;

			ConfigWriter.UpdateDeviceConfig(_deviceConfig);
		}

		/// <summary>
		/// Sets the recieved shade group 1 id
		/// </summary>
		/// <param name="id"></param>
		public void SetShadeGroup1Id(string id)
		{
			if (String.IsNullOrEmpty(id))
				return;

			var props = _deviceConfig.Properties as JObject;
			if (props == null)
			{
				Debug.LogVerbose(this, "SetShadeGroup1Id: Properties is not a JObject, unable to save new ID");
				return;
			}

			props["shadeGroup1Id"] = id;
			ShadeGroup1Id = id;

			ConfigWriter.UpdateDeviceConfig(_deviceConfig);
		}

		/// <summary>
		/// Sets the recieved shade group 2 id
		/// </summary>
		/// <param name="id"></param>
		public void SetShadeGroup2Id(string id)
		{
			if (String.IsNullOrEmpty(id))
				return;

			var props = _deviceConfig.Properties as JObject;
			if (props == null)
			{
				Debug.LogVerbose(this, "SetShadeGroup2Id: Properties is not a JObject, unable to save new ID");
				return;
			}

			props["shadeGroup2Id"] = id;
			ShadeGroup2Id = id;

			ConfigWriter.UpdateDeviceConfig(_deviceConfig);
		}

		/// <summary>
		/// Prints the list of scenes to console
		/// </summary>
		/// <example>
		/// devjson:1 {"deviceKey":"{deviceKey}", "methodName":"PrintScenes", "params":[]}
		/// </example>
		public void PrintScenes()
		{
			//Debug.Console(TraceLevel, this, new string('*', 80));
			//Debug.Console(TraceLevel, this, "Zone ID: {0}", IntegrationId);

			if (LightingScenes == null)
			{
				//Debug.Console(TraceLevel, this, "LightingScenes List is null");
				return;
			}

			//Debug.Console(TraceLevel, this, "Scene List ({0}-items):", LightingScenes.Count);
			for (var i = 0; i <= LightingScenes.Count; i++)
			{
				//Debug.Console(TraceLevel, this, "Scene '{0}': Id-'{1}', Name-'{2}'", i, LightingScenes[i].ID, LightingScenes[i].Name);
			}

			//Debug.Console(TraceLevel, this, new string('*', 80));
		}

		/// <summary>
		/// Adds device to dictionary
		/// </summary>
		/// <param name="integrationId"></param>
		/// <param name="device"></param>
		public void AddDevice(string integrationId, ILutronDevice device)
		{
			LutronDevices.Add(integrationId, device);
		}

		#region DebugLevels

		/// <summary>
		/// Trace level (0)
		/// </summary>
		public uint TraceLevel { get; set; }

		/// <summary>
		/// Debug level (1)
		/// </summary>
		public uint DebugLevel { get; set; }

		/// <summary>
		/// Verbose Level (2)
		/// </summary>        
		public uint VerboseLevel { get; set; }

		/// <summary>
		/// Resets debug levels for this device instancee
		/// </summary>
		/// <example>
		/// devjson:1 {"deviceKey":"{deviceKey}", "methodName":"ResetDebugLevels", "params":[]}
		/// </example>
		public void ResetDebugLevels()
		{
			TraceLevel = 0;
			DebugLevel = 1;
			VerboseLevel = 2;
		}

		/// <summary>
		/// Sets the debug levels for this device instance
		/// </summary>
		/// <example>
		/// devjson:1 {"deviceKey":"{deviceKey}", "methodName":"SetDebugLevels", "params":[{level, 0-2}]}
		/// </example>
		/// <param name="level"></param>
		public void SetDebugLevels(uint level)
		{
			TraceLevel = level;
			DebugLevel = level;
			VerboseLevel = level;
		}

		#endregion
	}
}