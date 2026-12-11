# Third-party notices

The Windows port of Cue includes or derives from the third-party works listed below.

## Cue (upstream)

The Windows port is a derivative of Cue (https://github.com/maccman/cue), used under the MIT License:

```
MIT License

Copyright (c) 2026 Cue Contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## .NET runtime

The installer bundles the .NET 10 and Windows Desktop (WPF) runtimes, copyright (c) .NET Foundation and
Contributors / Microsoft Corporation, under the MIT License (https://github.com/dotnet/runtime). The Windows SDK
projection (`Microsoft.Windows.SDK.NET.dll`, `WinRT.Runtime.dll`) and the Microsoft Visual C++ and Direct3D
redistributables in that bundle are copyright Microsoft Corporation and remain under Microsoft's terms.

## NuGet packages

| Package | Version | License | URL |
|---|---|---|---|
| `H.NotifyIcon.Wpf` | 2.4.1 | MIT | https://github.com/HavenDV/H.NotifyIcon |
| `H.NotifyIcon` | 2.4.1 | MIT | https://github.com/HavenDV/H.NotifyIcon |
| `H.GeneratedIcons.System.Drawing` | 2.4.1 | MIT | https://github.com/HavenDV/H.NotifyIcon |
| `CommunityToolkit.Mvvm` | 8.4.2 | MIT | https://github.com/CommunityToolkit/dotnet |
| `Microsoft.Extensions.DependencyInjection` | 10.0.15 | MIT | https://github.com/dotnet/runtime |
| `Microsoft.Extensions.DependencyInjection.Abstractions` | 10.0.15 | MIT | https://github.com/dotnet/runtime |
| `NAudio` (with `NAudio.Core`, `.Midi`, `.Wasapi`, `.WinMM`) | 3.3.0 | MIT | https://github.com/naudio/NAudio |
| `System.Numerics.Tensors` | 9.0.0 | MIT | https://github.com/dotnet/runtime |
| `Velopack` (library, installer and updater) | 1.2.161 | MIT | https://github.com/velopack/velopack |
| `org.k2fsa.sherpa.onnx` (sherpa-onnx managed wrapper and native runtime) | 2.0.3 | Apache-2.0 | https://github.com/k2-fsa/sherpa-onnx |
| onnxruntime (`onnxruntime.dll`, bundled in the sherpa-onnx runtime package) | 1.28.2 | MIT | https://github.com/microsoft/onnxruntime |
| `LiveChartsCore`, `LiveChartsCore.SkiaSharpView`, `LiveChartsCore.SkiaSharpView.WPF` | 2.2.0 | MIT | https://github.com/Live-Charts/LiveCharts2 |
| `SkiaSharp`, `SkiaSharp.NativeAssets.Win32`, `SkiaSharp.Views.Desktop.Common`, `SkiaSharp.Views.WPF`, `SkiaSharp.HarfBuzz` | 3.119.2 | MIT (native `libSkiaSharp` includes Skia, BSD-3-Clause) | https://github.com/mono/SkiaSharp |
| `HarfBuzzSharp`, `HarfBuzzSharp.NativeAssets.Win32` | 8.3.1.3 | MIT (native library includes HarfBuzz, "Old MIT") | https://github.com/mono/SkiaSharp |
| `OpenTK` and its `OpenTK.*` component packages | 4.3.0 | MIT | https://github.com/opentk/opentk |
| `OpenTK.GLWpfControl` | 4.2.3 | MIT | https://github.com/varon/GLWpfControl |
| `OpenTK.redist.glfw` (GLFW) | 3.3.0-pre20200830200122 | zlib/libpng | https://www.glfw.org/ |
| `Google.Apis`, `Google.Apis.Core`, `Google.Apis.Auth` | 1.79.0 | Apache-2.0 | https://github.com/googleapis/google-api-dotnet-client |
| `Google.Apis.Calendar.v3` | 1.78.0.4320 | Apache-2.0 | https://github.com/googleapis/google-api-dotnet-client |
| `NodaTime` | 3.2.2 | Apache-2.0 | https://nodatime.org/ |
| `Newtonsoft.Json` | 13.0.4 | MIT | https://www.newtonsoft.com/json |
| `Ical.Net` | 5.2.4 | MIT | https://github.com/ical-org/ical.net |
| `System.Security.Cryptography.ProtectedData` | 10.0.15 | MIT | https://github.com/dotnet/runtime |
| `System.Management` | 7.0.2 | MIT | https://github.com/dotnet/runtime |

### H.NotifyIcon, CommunityToolkit.Mvvm, Microsoft.Extensions.DependencyInjection, NAudio, Velopack

Copyright (c) havendv (H.NotifyIcon, H.GeneratedIcons); Copyright (c) .NET Foundation and Contributors
(CommunityToolkit.Mvvm); Copyright (c) Microsoft Corporation (Microsoft.Extensions.*). Each is licensed under the
MIT License, whose permission notice and disclaimer are reproduced under "Cue (upstream)" above.
Copyright (c) Mark Heath and contributors (NAudio); Copyright (c) Velopack Ltd (Velopack); same MIT terms.

### LiveCharts2, SkiaSharp, HarfBuzzSharp, OpenTK

Copyright (c) Alberto Rodriguez Orozco and LiveCharts contributors; Copyright (c) 2015-2016 Xamarin, Inc. and
Copyright (c) 2017-2018 Microsoft Corporation (SkiaSharp, HarfBuzzSharp); Copyright (c) Stefanos Apostolopoulos and
Team OpenTK. Each is licensed under the MIT License, whose permission notice and disclaimer are reproduced under
"Cue (upstream)" above. The notices for the bundled native Skia, HarfBuzz, and GLFW libraries follow below.

### Skia

Source: https://github.com/google/skia (bundled via `SkiaSharp.NativeAssets.Win32`, BSD-3-Clause):

```
Copyright (c) 2011 Google Inc. All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are
met:

   * Redistributions of source code must retain the above copyright
notice, this list of conditions and the following disclaimer.
   * Redistributions in binary form must reproduce the above
copyright notice, this list of conditions and the following disclaimer
in the documentation and/or other materials provided with the
distribution.
   * Neither the name of Google Inc. nor the names of its
contributors may be used to endorse or promote products derived from
this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
"AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT
OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

### HarfBuzz

Source: https://github.com/harfbuzz/harfbuzz (bundled via `HarfBuzzSharp.NativeAssets.Win32`, "Old MIT"):

```
HarfBuzz is licensed under the so-called "Old MIT" license.  Details follow.
For parts of HarfBuzz that are licensed under different licenses see individual
files names COPYING in subdirectories where applicable.

Copyright © 2010,2011,2012  Google, Inc.
Copyright © 2012  Mozilla Foundation
Copyright © 2011  Codethink Limited
Copyright © 2008,2010  Nokia Corporation and/or its subsidiary(-ies)
Copyright © 2009  Keith Stribley
Copyright © 2009  Martin Hosken and SIL International
Copyright © 2007  Chris Wilson
Copyright © 2006  Behdad Esfahbod
Copyright © 2005  David Turner
Copyright © 2004,2007,2008,2009,2010  Red Hat, Inc.
Copyright © 1998-2004  David Turner and Werner Lemberg

For full copyright notices consult the individual files in the package.


Permission is hereby granted, without written agreement and without
license or royalty fees, to use, copy, modify, and distribute this
software and its documentation for any purpose, provided that the
above copyright notice and the following two paragraphs appear in
all copies of this software.

IN NO EVENT SHALL THE COPYRIGHT HOLDER BE LIABLE TO ANY PARTY FOR
DIRECT, INDIRECT, SPECIAL, INCIDENTAL, OR CONSEQUENTIAL DAMAGES
ARISING OUT OF THE USE OF THIS SOFTWARE AND ITS DOCUMENTATION, EVEN
IF THE COPYRIGHT HOLDER HAS BEEN ADVISED OF THE POSSIBILITY OF SUCH
DAMAGE.

THE COPYRIGHT HOLDER SPECIFICALLY DISCLAIMS ANY WARRANTIES, INCLUDING,
BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND
FITNESS FOR A PARTICULAR PURPOSE.  THE SOFTWARE PROVIDED HEREUNDER IS
ON AN "AS IS" BASIS, AND THE COPYRIGHT HOLDER HAS NO OBLIGATION TO
PROVIDE MAINTENANCE, SUPPORT, UPDATES, ENHANCEMENTS, OR MODIFICATIONS.
```

### GLFW

Source: https://www.glfw.org/ (bundled via `OpenTK.redist.glfw`, zlib/libpng):

```
Copyright (c) 2002-2006 Marcus Geelnard
Copyright (c) 2006-2016 Camilla Löwy <elmindreda@glfw.org>

This software is provided 'as-is', without any express or implied
warranty. In no event will the authors be held liable for any damages
arising from the use of this software.

Permission is granted to anyone to use this software for any purpose,
including commercial applications, and to alter it and redistribute it
freely, subject to the following restrictions:

1. The origin of this software must not be misrepresented; you must not
   claim that you wrote the original software. If you use this software
   in a product, an acknowledgment in the product documentation would
   be appreciated but is not required.

2. Altered source versions must be plainly marked as such, and must not
   be misrepresented as being the original software.

3. This notice may not be removed or altered from any source
   distribution.
```

### Google API client libraries, NodaTime

Copyright Google LLC (Google.Apis*); Copyright Jon Skeet and the Noda Time authors (NodaTime). Licensed under the
Apache License, Version 2.0 (full text under "Apache License 2.0" below).

### Newtonsoft.Json, Ical.Net, System.*

Copyright (c) James Newton-King (Newtonsoft.Json); Copyright (c) ical-org (Ical.Net); Copyright (c) Microsoft
Corporation (System.*). Each is licensed under the MIT License, whose permission notice and disclaimer are
reproduced under "Cue (upstream)" above.

### sherpa-onnx

Copyright 2019-2023 Xiaomi Corporation. Licensed under the Apache License, Version 2.0 (full text under
"Apache License 2.0" below). The upstream repository ships no NOTICE file.

### onnxruntime

```
MIT License

Copyright (c) Microsoft Corporation

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Models

Cue does not bundle models; they are downloaded on first use (`Cue.Speech/Models/ModelManifest.cs`).

### Streaming Zipformer English 2023-06-21 (int8)

- `sherpa-onnx-streaming-zipformer-en-2023-06-21`, weights from the k2-fsa / icefall project
  (https://github.com/k2-fsa/icefall), ONNX files distributed by k2-fsa/sherpa-onnx.
- Source: https://huggingface.co/csukuangfj/sherpa-onnx-streaming-zipformer-en-2023-06-21
- License: Apache License, Version 2.0 (full text below).

### NVIDIA Parakeet TDT 0.6B v2 (optional high-accuracy download)

- Title: Parakeet TDT 0.6B v2. Author: NVIDIA.
- Model card: https://huggingface.co/nvidia/parakeet-tdt-0.6b-v2
- License: Creative Commons Attribution 4.0 International (CC-BY-4.0),
  https://creativecommons.org/licenses/by/4.0/
- Changes: converted to ONNX and int8-quantized by k2-fsa/sherpa-onnx
  (https://huggingface.co/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8). Cue does not modify the files.

### Silero VAD (optional high-accuracy download)

Source: https://github.com/snakers4/silero-vad

```
MIT License

Copyright (c) 2020-present Silero Team

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Apache License 2.0

Applies to sherpa-onnx, the Google API client libraries, NodaTime and the Zipformer weights listed above.

```
                                 Apache License
                           Version 2.0, January 2004
                        http://www.apache.org/licenses/

   TERMS AND CONDITIONS FOR USE, REPRODUCTION, AND DISTRIBUTION

   1. Definitions.

      "License" shall mean the terms and conditions for use, reproduction,
      and distribution as defined by Sections 1 through 9 of this document.

      "Licensor" shall mean the copyright owner or entity authorized by
      the copyright owner that is granting the License.

      "Legal Entity" shall mean the union of the acting entity and all
      other entities that control, are controlled by, or are under common
      control with that entity. For the purposes of this definition,
      "control" means (i) the power, direct or indirect, to cause the
      direction or management of such entity, whether by contract or
      otherwise, or (ii) ownership of fifty percent (50%) or more of the
      outstanding shares, or (iii) beneficial ownership of such entity.

      "You" (or "Your") shall mean an individual or Legal Entity
      exercising permissions granted by this License.

      "Source" form shall mean the preferred form for making modifications,
      including but not limited to software source code, documentation
      source, and configuration files.

      "Object" form shall mean any form resulting from mechanical
      transformation or translation of a Source form, including but
      not limited to compiled object code, generated documentation,
      and conversions to other media types.

      "Work" shall mean the work of authorship, whether in Source or
      Object form, made available under the License, as indicated by a
      copyright notice that is included in or attached to the work
      (an example is provided in the Appendix below).

      "Derivative Works" shall mean any work, whether in Source or Object
      form, that is based on (or derived from) the Work and for which the
      editorial revisions, annotations, elaborations, or other modifications
      represent, as a whole, an original work of authorship. For the purposes
      of this License, Derivative Works shall not include works that remain
      separable from, or merely link (or bind by name) to the interfaces of,
      the Work and Derivative Works thereof.

      "Contribution" shall mean any work of authorship, including
      the original version of the Work and any modifications or additions
      to that Work or Derivative Works thereof, that is intentionally
      submitted to Licensor for inclusion in the Work by the copyright owner
      or by an individual or Legal Entity authorized to submit on behalf of
      the copyright owner. For the purposes of this definition, "submitted"
      means any form of electronic, verbal, or written communication sent
      to the Licensor or its representatives, including but not limited to
      communication on electronic mailing lists, source code control systems,
      and issue tracking systems that are managed by, or on behalf of, the
      Licensor for the purpose of discussing and improving the Work, but
      excluding communication that is conspicuously marked or otherwise
      designated in writing by the copyright owner as "Not a Contribution."

      "Contributor" shall mean Licensor and any individual or Legal Entity
      on behalf of whom a Contribution has been received by Licensor and
      subsequently incorporated within the Work.

   2. Grant of Copyright License. Subject to the terms and conditions of
      this License, each Contributor hereby grants to You a perpetual,
      worldwide, non-exclusive, no-charge, royalty-free, irrevocable
      copyright license to reproduce, prepare Derivative Works of,
      publicly display, publicly perform, sublicense, and distribute the
      Work and such Derivative Works in Source or Object form.

   3. Grant of Patent License. Subject to the terms and conditions of
      this License, each Contributor hereby grants to You a perpetual,
      worldwide, non-exclusive, no-charge, royalty-free, irrevocable
      (except as stated in this section) patent license to make, have made,
      use, offer to sell, sell, import, and otherwise transfer the Work,
      where such license applies only to those patent claims licensable
      by such Contributor that are necessarily infringed by their
      Contribution(s) alone or by combination of their Contribution(s)
      with the Work to which such Contribution(s) was submitted. If You
      institute patent litigation against any entity (including a
      cross-claim or counterclaim in a lawsuit) alleging that the Work
      or a Contribution incorporated within the Work constitutes direct
      or contributory patent infringement, then any patent licenses
      granted to You under this License for that Work shall terminate
      as of the date such litigation is filed.

   4. Redistribution. You may reproduce and distribute copies of the
      Work or Derivative Works thereof in any medium, with or without
      modifications, and in Source or Object form, provided that You
      meet the following conditions:

      (a) You must give any other recipients of the Work or
          Derivative Works a copy of this License; and

      (b) You must cause any modified files to carry prominent notices
          stating that You changed the files; and

      (c) You must retain, in the Source form of any Derivative Works
          that You distribute, all copyright, patent, trademark, and
          attribution notices from the Source form of the Work,
          excluding those notices that do not pertain to any part of
          the Derivative Works; and

      (d) If the Work includes a "NOTICE" text file as part of its
          distribution, then any Derivative Works that You distribute must
          include a readable copy of the attribution notices contained
          within such NOTICE file, excluding those notices that do not
          pertain to any part of the Derivative Works, in at least one
          of the following places: within a NOTICE text file distributed
          as part of the Derivative Works; within the Source form or
          documentation, if provided along with the Derivative Works; or,
          within a display generated by the Derivative Works, if and
          wherever such third-party notices normally appear. The contents
          of the NOTICE file are for informational purposes only and
          do not modify the License. You may add Your own attribution
          notices within Derivative Works that You distribute, alongside
          or as an addendum to the NOTICE text from the Work, provided
          that such additional attribution notices cannot be construed
          as modifying the License.

      You may add Your own copyright statement to Your modifications and
      may provide additional or different license terms and conditions
      for use, reproduction, or distribution of Your modifications, or
      for any such Derivative Works as a whole, provided Your use,
      reproduction, and distribution of the Work otherwise complies with
      the conditions stated in this License.

   5. Submission of Contributions. Unless You explicitly state otherwise,
      any Contribution intentionally submitted for inclusion in the Work
      by You to the Licensor shall be under the terms and conditions of
      this License, without any additional terms or conditions.
      Notwithstanding the above, nothing herein shall supersede or modify
      the terms of any separate license agreement you may have executed
      with Licensor regarding such Contributions.

   6. Trademarks. This License does not grant permission to use the trade
      names, trademarks, service marks, or product names of the Licensor,
      except as required for reasonable and customary use in describing the
      origin of the Work and reproducing the content of the NOTICE file.

   7. Disclaimer of Warranty. Unless required by applicable law or
      agreed to in writing, Licensor provides the Work (and each
      Contributor provides its Contributions) on an "AS IS" BASIS,
      WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or
      implied, including, without limitation, any warranties or conditions
      of TITLE, NON-INFRINGEMENT, MERCHANTABILITY, or FITNESS FOR A
      PARTICULAR PURPOSE. You are solely responsible for determining the
      appropriateness of using or redistributing the Work and assume any
      risks associated with Your exercise of permissions under this License.

   8. Limitation of Liability. In no event and under no legal theory,
      whether in tort (including negligence), contract, or otherwise,
      unless required by applicable law (such as deliberate and grossly
      negligent acts) or agreed to in writing, shall any Contributor be
      liable to You for damages, including any direct, indirect, special,
      incidental, or consequential damages of any character arising as a
      result of this License or out of the use or inability to use the
      Work (including but not limited to damages for loss of goodwill,
      work stoppage, computer failure or malfunction, or any and all
      other commercial damages or losses), even if such Contributor
      has been advised of the possibility of such damages.

   9. Accepting Warranty or Additional Liability. While redistributing
      the Work or Derivative Works thereof, You may choose to offer,
      and charge a fee for, acceptance of support, warranty, indemnity,
      or other liability obligations and/or rights consistent with this
      License. However, in accepting such obligations, You may act only
      on Your own behalf and on Your sole responsibility, not on behalf
      of any other Contributor, and only if You agree to indemnify,
      defend, and hold each Contributor harmless for any liability
      incurred by, or claims asserted against, such Contributor by reason
      of your accepting any such warranty or additional liability.

   END OF TERMS AND CONDITIONS

   APPENDIX: How to apply the Apache License to your work.

      To apply the Apache License to your work, attach the following
      boilerplate notice, with the fields enclosed by brackets "[]"
      replaced with your own identifying information. (Don't include
      the brackets!)  The text should be enclosed in the appropriate
      comment syntax for the file format. We also recommend that a
      file or class name and description of purpose be included on the
      same "printed page" as the copyright notice for easier
      identification within third-party archives.

   Copyright [yyyy] [name of copyright owner]

   Licensed under the Apache License, Version 2.0 (the "License");
   you may not use this file except in compliance with the License.
   You may obtain a copy of the License at

       http://www.apache.org/licenses/LICENSE-2.0

   Unless required by applicable law or agreed to in writing, software
   distributed under the License is distributed on an "AS IS" BASIS,
   WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
   See the License for the specific language governing permissions and
   limitations under the License.
```
