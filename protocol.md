# DeskLink 通信协议 v1

DeskLink 由 Windows 主机端和 Android 客户端组成。Windows 监听 TCP 端口（默认 `47821`），Android 主动连接。BLE 是可选的备用通道，只传输小消息，不传输文件。

## 1. 局域网发现

- UDP 端口：`47822`
- Android 向 `255.255.255.255:47822` 广播 ASCII 文本：
  ```
  DESKLINK_DISCOVER_V1
  ```
- Windows 收到后向来源地址单播一个 UTF-8 JSON：
  ```json
  {
    "magic": "DESKLINK",
    "name": "我的电脑",
    "host": "192.168.1.20",
    "port": 47821,
    "pairing": true,
    "version": "1.6.0",
    "platform": "windows"
  }
  ```
- Windows 也会每 3 秒向 `255.255.255.255:47822` 广播同样的发现包，方便 Android 前台服务被动发现（可选项）。

## 2. TCP 帧

每个消息是：

```
+----------------+---------------------------+
| 4 字节大端长度 | UTF-8 JSON（长度字节）     |
+----------------+---------------------------+
```

长度上限 4 MiB（文件头也使用此帧）。文件内容在 `file_begin` 帧之后直接发送原始字节，长度由 `size` 字段指定；文件内容结束后才是下一个帧。

TCP 连接建立后 10 秒内必须发送 `hello`。心跳间隔 15 秒，超过 45 秒无消息则断开。

## 3. 配对

Windows 设置中显示 6 位配对码，默认要求配对。

首次连接：

```json
{"type":"hello","deviceId":"a1b2c3d4e5f6","deviceName":"Pixel 8","appVersion":"1.6.0","code":"123456"}
```

Windows 校验配对码后返回并持久化一个随机 token：

```json
{
  "type": "hello_ok",
  "serverName": "我的电脑",
  "serverVersion": "1.6.0",
  "token": "<64 位随机串>",
  "port": 47821,
  "autoClipboard": true,
  "apps": [{"id":"app1","label":"记事本","target":"C:\\Windows\\notepad.exe"}]
}
```

`autoClipboard` 表示 Windows 端是否开启自动剪贴板；`apps` 是电脑应用标签，Android 保存后在快捷按钮编辑器中显示。

以后 Android 使用 token：

```json
{"type":"hello","deviceId":"a1b2c3d4e5f6","deviceName":"Pixel 8","appVersion":"1.6.0","token":"<token>"}
```

失败：

```json
{"type":"hello_err","reason":"pairing_required","message":"配对码错误"}
```

`reason` 取值：`pairing_required`、`bad_token`、`bad_request`、`busy`。

## 4. 消息

### 通用

| type | 方向 | 字段 | 说明 |
|---|---|---|---|
| `ping` | 双向 | `t` | 心跳 |
| `pong` | 双向 | `t` | 心跳应答 |
| `ack` | 双向 | `id`,`ok`,`error` | 命令结果 |
| `toast` | 双向 | `text` | 提示信息 |
| `get_apps` | Android→Win | `id` | 请求电脑应用标签 |
| `apps` | Win→Android | `apps` | 应用标签数组；电脑增删应用后主动广播 |
| `config` | Win→Android | `autoClipboard` | 自动剪贴板设置变化 |

### 剪贴板

| type | 方向 | 字段 | 说明 |
|---|---|---|---|
| `clip_get` | Android→Win | `id` | 请求 Windows 剪贴板 |
| `clip` | Win→Android | `text`,`id` | 剪贴板内容 |
| `clip_set` | Android→Win | `text`,`id` | 写入 Windows 剪贴板 |
| `clip_set_paste` | Android→Win | `text`,`id` | 写入剪贴板并在当前窗口粘贴 |
| `clip_copy` | Android→Win | `id` | 模拟 Ctrl+C，读取当前选中内容并返回 `clip` |
| `clip_push` | Win→Android | `text` | 手动把文本/剪贴板推送到手机 |
| `get_phone_text` | Win→Android | 无 | 请求手机当前剪贴板文本 |
| `phone_text` | Android→Win | `text` | 返回手机当前文本 |

剪贴板文本上限 2 MiB。自动同步时：

- 自动剪贴板已停用；`clip_push`/`clip_set` 目前只用于手动“文本传输”；
- 手机“发送文本到电脑”通过 `action=set_text` 写入 Windows 剪贴板；
- 电脑“发送文本到手机”通过 `clip_push` 写入 Android 剪贴板；
- 电脑“读取手机文本”发送 `get_phone_text`，Android 回 `phone_text`。

### 快捷动作

Android 发送：

```json
{"type":"action","id":"...","action":"open_url","arg":"https://example.com"}
```

支持：

| action | arg | Windows 行为 |
|---|---|---|
| `open_url` | http/https URL（可省略协议） | 默认浏览器打开 |
| `open_app` | 可执行文件、协议、应用名或应用标签 | `Process.Start` |
| `set_text` | 文本 | 写入 Windows 剪贴板（手动文本传输） |
| `open_app_label` | `apps[].id` 或标签名 | 查找应用标签并启动对应目标 |
| `hotkey` | `ctrl+c` / `ctrl+shift+s` / `alt+tab` | 在电脑当前窗口发送按键组合 |
| `system` | `lock` / `sleep` / `show_desktop` / `mute` / `volume_up` / `volume_down` / `close_window` / `task_manager` | 系统控制 |
| `window` | `left` / `right` / `maximize` / `minimize` / `center` / `next_monitor` | 调整前台窗口 |
| `paste_text` | 文本 | 写入剪贴板并 Ctrl+V（等同 `clip_set_paste`） |

Windows 返回 `ack`。失败时 `ok=false`，`error` 为错误描述。

### 文件

任意方向：

```json
{"type":"file_begin","id":"f-...","name":"照片.jpg","size":1234567,"mime":"image/jpeg"}
```

紧接着发送 `size` 字节原始内容。接收方保存完成后发送：

```json
{"type":"file_done","id":"f-...","ok":true,"path":"..."}
```

`file_begin` 后如果连接断开，接收方删除临时文件。文件和剪贴板不通过 BLE 传输。

## 5. BLE 备用通道

- 服务 UUID：`6d5f0001-2f6a-4b8e-9f30-6c1d2a7b8c90`
- RX（Windows 写入）：`6d5f0002-2f6a-4b8e-9f30-6c1d2a7b8c90`
- TX（Android 通知）：`6d5f0003-2f6a-4b8e-9f30-6c1d2a7b8c90`
- Android 广播名称：`DeskLink-<deviceId>`
- BLE 上的消息是 UTF-8 JSON + `\n`，按 1 字节分包头切片：
  - `0x01` 开始
  - `0x02` 中间
  - `0x03` 结束
  - `0x04` 单包
- 每条 BLE 消息上限 48 KiB。只允许剪贴板、动作和心跳消息。
- 首次 BLE 鉴权：
  ```json
  {"type":"ble_hello","deviceId":"a1b2c3d4e5f6","token":"<token>"}
  ```
  Android 回 `{"type":"ble_ok"}` 或 `{"type":"ble_err","reason":"..."}`。
- BLE 不传文件，`file_begin` 会被拒绝。

## 6. 安全说明

- 局域网内使用 token 认证，但 TCP 数据本身不加密。请只在可信 Wi-Fi 使用。
- 配对码只在首次配对时使用；token 保存在两端。
- `open_app` 只允许启动程序或协议，不提供任意 shell 命令执行。
- `hotkey` / `system` / `window` 只能由已配对设备触发；请只允许自己信任的设备配对。
- Windows 端可随时重置配对码和全部 token。
