# Third-party notices

audiomixer redistributes the following third-party components.

## RNNoise (native `rnnoise.dll`)

Used for the mic's AI noise suppression (`src/AudioMixer.Engine/Dsp/Mic/NoiseSuppressor.cs`, called through our own P/Invoke).

- Project: https://gitlab.xiph.org/xiph/rnnoise (mirror: https://github.com/xiph/rnnoise)
- License: BSD-3-Clause (text below)
- Binary source: NuGet package [`YellowDogMan.RRNoise.NET` 0.1.9](https://www.nuget.org/packages/YellowDogMan.RRNoise.NET/0.1.9)
  (project https://github.com/Yellow-Dog-Man/RNNoise.Net, package license MIT), file `runtimes/win-x64/native/rnnoise.dll`.
  Only the native asset is consumed (`IncludeAssets="native"`); the package's managed wrapper is not used or shipped.
- `rnnoise.dll` (win-x64, PE machine AMD64, 143,360 bytes) SHA-256:
  `12e19bf7a18d13e092a5fbe5a7c5b2081f5e7b56f6d77aeab5837335f44ceedf`
- Package SHA-512 (NuGet, base64): `nMCf5D3+P7E9i4lRhf6MHHgkqpCeAd6/0esUF+9Nc3WIo0mseLZFzVDNax7eTyK2BM9VWXz7ZZecZHs/rDxxcg==`
- Note: in this package version the `win-x86` folder contains the same x64 binary. audiomixer runs as an x64 process only.

```
Copyright (c) 2017, Mozilla
Copyright (c) 2007-2017, Jean-Marc Valin
Copyright (c) 2005-2017, Xiph.Org Foundation
Copyright (c) 2003-2004, Mark Borgerding

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions
are met:

- Redistributions of source code must retain the above copyright
notice, this list of conditions and the following disclaimer.

- Redistributions in binary form must reproduce the above copyright
notice, this list of conditions and the following disclaimer in the
documentation and/or other materials provided with the distribution.

- Neither the name of the Xiph.Org Foundation nor the names of its
contributors may be used to endorse or promote products derived from
this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
``AS IS'' AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
A PARTICULAR PURPOSE ARE DISCLAIMED.  IN NO EVENT SHALL THE FOUNDATION
OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```
