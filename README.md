# CMB Companion

Talk to a Mate Engine avatar with live Codex replies, local Kokoro speech and optional Windows actions. The bridge runs on loopback and uses the avatar's chat window.

Use Python 3.10 or newer and install [Mate Engine](https://github.com/shinyflvre/Mate-Engine/releases) with [Custom LLM API](https://github.com/maoxig/MateEngine-CustomLLMAPI#installation). Live replies require the signed-in [Codex CLI](https://learn.chatgpt.com/docs/non-interactive-mode).

From this folder in PowerShell:

```powershell
python -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r requirements.txt
.\.venv\Scripts\python.exe -m uvicorn bridge:app --host 127.0.0.1 --port 8000
```

In Custom LLM API (`J`), enable the proxy and set the endpoint to `http://127.0.0.1:8000/v1/chat/completions`. Select OpenAI and the `chatml` template. Set the model to `mate-bridge` and the API key field to `local-demo`, a placeholder that selects the mod's streaming compatibility mode. Save the settings and restart Mate Engine if its chat has already connected to another backend.

Ordinary prompts have a 20% chance of locking that chat. Say `please` or start with `fine` to release a pending request. Start with `!now` or `serious` to bypass the roll. An override without a new prompt releases the pending request. Each reply reports the gate decision in the `X-Mate-Gate` response header.

For live chat with voice, install `kokoro-onnx` in the bridge's Python environment, confirm `codex login status` succeeds, and point `MATE_VOICE_DIR` to the folder containing `kokoro-v1.0.int8.onnx` and `voices-v1.0.bin`. The files used here were downloaded from the [Kokoro ONNX v1.0 release](https://github.com/thewh1teagle/kokoro-onnx/releases/tag/model-files-v1.0).

```powershell
.\.venv\Scripts\python.exe -m pip install kokoro-onnx
$env:MATE_CHAT_BACKEND = 'codex'
$env:MATE_VOICE_DIR = 'D:\desktop mate\companion-voice'
$env:MATE_VOICE = 'af_sky'
.\.venv\Scripts\python.exe -m uvicorn bridge:app --host 127.0.0.1 --port 8000
```

Live dialogue sends recent turns to the model through the signed-in Codex CLI. The persona asks the model to match the user's language. The installed Sky voice is configured for English and plays spoken replies through Windows' default output device.

## Give the companion a workspace

Create a folder for the files you want the companion to use. Keep the API endpoint on loopback. Set a random pairing token as the mod preset's API key, and set the same token in `MATE_ACTION_TOKEN` before launching the bridge. The token stays on your computer. Use `local-demo` with the desktop actions disabled.

```powershell
$workspace = New-Item -ItemType Directory -Force '.\companion-workspace'
$env:MATE_ACTION_ROOT = $workspace.FullName
$env:MATE_ACTION_TOKEN = [Convert]::ToHexString([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
# Set the preset's API key to the value of MATE_ACTION_TOKEN in the mod panel and save.
.\.venv\Scripts\python.exe -m uvicorn bridge:app --host 127.0.0.1 --port 8000
```

Try these in the avatar chat.

- `Please create notes.txt and write “Ideas for Friday”.`
- `Please replace “Friday” with “Saturday” in notes.txt.`
- `Please read notes.txt.`
- `Serious, minimize the Notepad window.`

The model proposes an action. The local bridge checks the request and reports the result in chat and speech. It supports new files, reading, appending, exact-text replacement and minimizing a uniquely matched window. File actions use relative paths and UTF-8 text within the configured workspace. A request asks for a single action at a time.

## Outfits and dancing

- The avatar's **Clothes** menu or `Tab` can toggle clothes and accessories included by the avatar creator with `MEClothes`. An avatar with no outfit toggles needs a compatible outfit-enabled `.me` avatar or a revised model. [MateSDK outfit controls](https://github.com/shinyflvre/Mate-Engine/wiki/MateSDK#meclothes)
- The song search shows the installed dance library. Add a compatible dance using Mate Engine's dance import controls, or place legacy `.unity3d` dances in `MateEngineX_Data/StreamingAssets/CustomDances`. [Mate Engine dance formats](https://github.com/shinyflvre/Mate-Engine/wiki/Create-a-Dance-Mod)

The lock is in memory and resets on restart. Requests share the desktop chat by default. Other API clients can use the standard `user` field or the `X-Mate-Session` header to keep a separate conversation. Set `$env:MATE_STUBBORN_CHANCE = '1'` before starting Uvicorn to force the lock for ordinary prompts, or use `0` to disable random refusals.

```powershell
Invoke-RestMethod 'http://127.0.0.1:8000/health'
$body = @{model='mate-bridge'; messages=@(@{role='user'; content='!now test the bridge'})} | ConvertTo-Json -Depth 5
Invoke-RestMethod 'http://127.0.0.1:8000/v1/chat/completions' -Method Post -ContentType 'application/json' -Body $body
```
