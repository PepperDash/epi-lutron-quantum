# Essentials Lutrion Quantum Plugin

## Device Config

### Lutron Quantum

``` json
{
    "key": "lights1",
	"name": "Lutron QS",
	"type": "lutronQuantum",
	"group": "plugin",
	"properties": {
		"control": {
			"method": "com",
			"controlPortDevKey": "processor",
			"controlPortNumber": 1,
			"comParams": {
				"protocol": "RS232",
				"baudRate": 115200,
				"dataBits": 8,
				"parity": "None",
				"stopBits": 1,
				"softwareHandshake": "None",
				"hardwareHandshake": "None"
			},
			"tcpSshProperties": {
				"address": "",
				"port": 23,
				"username": "",
				"password": "",
				"autoReconnect": true,
				"autoReconnectIntervalMs": 10000
			}
		},
		"username": "admin",
		"password": "lutron",
		"integrationId": "1",
		"shadeGroup1Id": "11",
		"shadeGroup2Id": "12",
		"scenes": [
			{
				"name": "Lights Full",
				"id": 1
			},
			{
				"name": "Lights Med",
				"id": 2
			},
			{
				"name": "Lights Low",
				"id": 3
			},
			{
				"name": "Lights Off",
				"id": 0
			}
		]
	}
}       
```

### Lutron QSE-IO

```json
{
	"key": "qse-io1",
	"name": "Lutron QSE-IO",
	"type": "lutronQseIo",
	"group": "plugin",
	"properties": {
		"lightingDeviceKey": "lights1",
		"integrationId": "21"
	}
}
```

### Bridge

```json
{
	"key": "plugin-bridge",
	"uid": 11,
	"name": "Plugin Bridge",
	"group": "api",
	"type": "eiscApiAdvanced",
	"properties": {
		"control": {
			"tcpSshProperties": {
				"address": "127.0.0.2",
				"port": 0
			},
			"ipid": "A1",
			"method": "ipidTcp"
		},
		"devices": [
			{
				"deviceKey": "lights1",
				"joinStart": 1
			},
			{
				"deviceKey": "qse-io1",
				"joinStart": 71
			}

		]
	}
}
```

## Login Failure Backoff

When the processor rejects the login, the QSE-CI-NWK-E replies `failed login` and prompts `login:` again. After repeated failures it replies `Login Locked for 15 Mins` and refuses every login, even a correct one, for 15 minutes. Answering each prompt would retry hundreds of times per second and keep the processor locked indefinitely.

The NWK also reads any line sent at the login prompt (a poll or a scene command) as a login attempt. Over Telnet the plugin therefore sends nothing but the login until the processor replies `connection established`; it then subscribes to monitoring (`#MONITORING`) and polls the current scene straight away, so scene feedback is instant. A `login:` prompt on a session that was already logged in is answered with one new login.

The plugin sends the login once per connection and, when it is rejected, disconnects and waits before reconnecting:

| Reply from the processor | Wait before reconnecting | Config property (ms) |
|---|---|---|
| `failed login`, `bad login`, `connection in use`, or a repeated `login:` prompt | 2 minutes | `loginFailureBackoffMs` (default `120000`) |
| `Login Locked` | 16 minutes | `loginLockoutBackoffMs` (default `960000`) |

Each rejection is logged as a warning. Normal reconnects after a dropped connection still use the client's `autoReconnectIntervalMs`. RS232 connections are not affected.

```json
"properties": {
	"loginFailureBackoffMs": 120000,
	"loginLockoutBackoffMs": 960000
}
```

After correcting the login, reconnect without waiting for the backoff to end:

```
devjson:1 {"deviceKey":"{deviceKey}", "methodName":"ClearLoginBackoff", "params":[]}
```

A processor that already reported `Login Locked` stays locked until its 15 minutes expire.

## Join Map

### Lutron Quantum Lighing BridgeJoinMap

#### Digitals

| Join Number | Join Span | Description                               | Type          | Capabilities |
| ----------- | --------- | ----------------------------------------- | ------------- | ------------ |
| 1           | 1         | Lighting Controller Online                | Digital       | ToSIMPL      |
| 1           | 1         | Lighting Controller Select Scene By Index | Digital       | FromSIMPL    |
| 2           | 1         | Raise lighting level                      | Digital       | FromSIMPL    |
| 3           | 1         | Raise lighting level                      | Digital       | FromSIMPL    |
| 11          | 10        | Lighting Controller Select Scene          | DigitalSerial | ToFromSIMPL  |
| 41          | 10        | Lighting Controller Button Visibility     | Digital       | ToSIMPL      |
| 61          | 1         | Raise Shade Group 1                       | Digital       | FromSIMPL    |
| 62          | 1         | Lower Shade Group 1                       | Digital       | FromSIMPL    |
| 63          | 1         | Raise Shade Group 2                       | Digital       | FromSIMPL    |
| 64          | 1         | Lower Shade Group 2                       | Digital       | FromSIMPL    |

#### Analogs

| Join Number | Join Span | Description                                  | Type   | Capabilities |
| ----------- | --------- | -------------------------------------------- | ------ | ------------ |
| 1           | 1         | Device communication monitor status feedback | Analog | ToSIMPL      |
| 2           | 1         | Device socket status feedback                | Analog | ToSIMPL      |

#### Serials

| Join Number | Join Span | Description                            | Type          | Capabilities |
| ----------- | --------- | -------------------------------------- | ------------- | ------------ |
| 1           | 1         | Device Name                            | Serial        | ToSIMPL      |
| 1           | 1         | Lighting Controller Set Integration Id | Serial        | FromSIMPL    |
| 2           | 1         | Sets the Shade Group 1 ID              | Serial        | FromSIMPL    |
| 3           | 1         | Sets the Shade Group 2 ID              | Serial        | FromSIMPL    |
| 4           | 1         | Command Passthru                       | Serial        | ToFromSIMPL  |
| 11          | 10        | Lighting Controller Select Scene       | DigitalSerial | ToFromSIMPL  |

### Lutron QSE-IO BridgeJoinMap

#### Digitals

| Join Number | Join Span | Description              | Type    | Capabilities |
| ----------- | --------- | ------------------------ | ------- | ------------ |
| 1           | 5         | Contact closure feedback | Digital | ToSIMPL      |

#### Analogs

| Join Number | Join Span | Description | Type | Capabilities |
| ----------- | --------- | ----------- | ---- | ------------ |

#### Serials

| Join Number | Join Span | Description | Type   | Capabilities |
| ----------- | --------- | ----------- | ------ | ------------ |
| 1           | 1         | Device Name | Serial | ToSIMPL      |

## DEVJSON Commands

```json
devjson:1 {"deviceKey":"lights1", "methodName":"PrintScenes", "params":[]}
devjson:1 {"deviceKey":"lights1", "methodName":"SelectScene", "params":[1]}
devjson:1 {"deviceKey":"lights1", "methodName":"MasterRaise", "params":[]}
devjson:1 {"deviceKey":"lights1", "methodName":"MasterLower", "params":[]}
devjson:1 {"deviceKey":"lights1", "methodName":"MasterRaiseLowerStop", "params":[]}
devjson:1 {"deviceKey":"lights1", "methodName":"ShadeGroupRaise", "params":[1]}
devjson:1 {"deviceKey":"lights1", "methodName":"ShadeGroupLower", "params":[1]}

devjson:1 {"deviceKey":"lights1", "methodName":"ResetDebugLevels", "params":[]}
devjson:1 {"deviceKey":"lights1", "methodName":"SetDebugLevels", "params":[2]}
```
<!-- START Minimum Essentials Framework Versions -->
### Minimum Essentials Framework Versions

- 2.12.1
- 2.12.1
<!-- END Minimum Essentials Framework Versions -->
<!-- START Config Example -->
### Config Example

```json
{
    "key": "GeneratedKey",
    "uid": 1,
    "name": "GeneratedName",
    "type": "LutronQuantumProperties",
    "group": "Group",
    "properties": {
        "control": "SampleValue",
        "username": "SampleString",
        "password": "SampleString",
        "pollTimeMs": 0,
        "warningTimeoutMs": 0,
        "errorTimeoutMs": 0,
        "loginFailureBackoffMs": 0,
        "loginLockoutBackoffMs": 0,
        "integrationId": "SampleString",
        "shadeGroup1Id": "SampleString",
        "shadeGroup2Id": "SampleString",
        "scenes": [
            "SampleValue"
        ]
    }
}
```
<!-- END Config Example -->
<!-- START Supported Types -->

<!-- END Supported Types -->
<!-- START Join Maps -->
### Join Maps

#### Digitals

| Join | Type (RW) | Description |
| --- | --- | --- |
| 1 | R | Contact closure feedback |

#### Serials

| Join | Type (RW) | Description |
| --- | --- | --- |
| 1 | R | Device Name |
<!-- END Join Maps -->
<!-- START Interfaces Implemented -->
### Interfaces Implemented

- ILutronDevice
<!-- END Interfaces Implemented -->
<!-- START Base Classes -->
### Base Classes

- GenericLightingJoinMap
- LightingBase
- JoinMapBaseAdvanced
- EssentialsBridgeableDevice
<!-- END Base Classes -->
<!-- START Public Methods -->
### Public Methods

- public void ClearLoginBackoff()
- public void SendText(string text)
- public void SubscribeToFeedback()
- public void Poll()
- public void MasterRaise()
- public void MasterLower()
- public void MasterRaiseLowerStop()
- public void ShadeGroupRaise(string id)
- public void ShadeGroupLower(string id)
- public void SetIntegrationId(string id)
- public void SetShadeGroup1Id(string id)
- public void SetShadeGroup2Id(string id)
- public void PrintScenes()
- public void AddDevice(string integrationId, ILutronDevice device)
- public void ResetDebugLevels()
- public void SetDebugLevels(uint level)
- public void DeviceInitialize()
- public void ProcessResponse(string[] message)
- public void ResetDebugLevels()
- public void SetDebugLevels(uint level)
<!-- END Public Methods -->
<!-- START Bool Feedbacks -->
### Bool Feedbacks

- Feedback
- OnlineFeedback
<!-- END Bool Feedbacks -->
<!-- START Int Feedbacks -->
### Int Feedbacks

- CommunicationMonitorFeedback
- SocketStatusFeedback
<!-- END Int Feedbacks -->
<!-- START String Feedbacks -->

<!-- END String Feedbacks -->
