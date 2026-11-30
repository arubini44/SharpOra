# Third-party notices

SharpOra is a C# implementation of the Oracle Net (TNS/TTC) wire protocol. The
protocol is not publicly documented, so its behaviour was ported from the
open-source projects listed below. The ported C# code is a derivative work of
those projects. Their copyright and license notices are reproduced here as
their licenses require.

Source files that contain ported logic name the upstream project and version in
a comment at the top of the file.

SharpOra does not contain code from proprietary sources such as ODP.NET or the
Oracle JDBC driver.

The SharpOra library has no third-party runtime dependencies. The test projects
reference `Oracle.ManagedDataAccess.Core` (differential tests) and `Dapper`
(compatibility tests). These packages are not distributed with the SharpOra
package and are covered by their own licenses.

---

## python-oracledb

- Project: https://github.com/oracle/python-oracledb
- Version ported from: 26.3.0b1 (commit `78fd1cb`)
- Used for: TNS packets, capabilities and data-type negotiation, O5LOGON
  authentication, execute/fetch messages, LOB operations, read/write buffers,
  and the NUMBER, DATE/TIMESTAMP and ROWID codecs.
- License: dual-licensed under the Universal Permissive License (UPL) 1.0 and
  the Apache License 2.0. The license text follows.

```text
Copyright (c) 2016, 2026 Oracle and/or its affiliates.

This software is dual-licensed to you under the Universal Permissive License
(UPL) 1.0 as shown at https://oss.oracle.com/licenses/upl and Apache License
2.0 as shown at http://www.apache.org/licenses/LICENSE-2.0. You may choose
either license.

If you elect to accept the software under the Apache License, Version 2.0,
the following applies:

Licensed under the Apache License, Version 2.0 (the "License");
you may not use this file except in compliance with the License.
You may obtain a copy of the License at

   https://www.apache.org/licenses/LICENSE-2.0

Unless required by applicable law or agreed to in writing, software
distributed under the License is distributed on an "AS IS" BASIS,
WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
See the License for the specific language governing permissions and
limitations under the License.


The Universal Permissive License (UPL), Version 1.0
===================================================

Subject to the condition set forth below, permission is hereby granted to any
person obtaining a copy of this software, associated documentation and/or data
(collectively the "Software"), free of charge and under any and all copyright
rights in the Software, and any and all patent rights owned or freely
licensable by each licensor hereunder covering either (i) the unmodified
Software as contributed to or provided by such licensor, or (ii) the Larger
Works (as defined below), to deal in both

(a) the Software, and

(b) any piece of software and/or hardware listed in the lrgrwrks.txt file if
    one is included with the Software (each a "Larger Work" to which the
    Software is contributed by such licensors),

without restriction, including without limitation the rights to copy, create
derivative works of, display, perform, and distribute the Software and make,
use, sell, offer for sale, import, export, have made, and have sold the
Software and the Larger Work(s), and to sublicense the foregoing rights on
either these or other terms.

This license is subject to the following condition:

The above copyright notice and either this complete permission notice or at a
minimum a reference to the UPL must be included in all copies or substantial
portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

The full text of the Apache License 2.0 is in [LICENSE.md](LICENSE.md).

---

## go-ora

- Project: https://github.com/sijms/go-ora (`v2/`)
- Used for: cross-checking protocol details that python-oracledb does not cover
  or where its behaviour was unclear (for example, the layout of prefetched LOB
  data).
- License: MIT. The license text follows.

```text
MIT License

Copyright (c) 2020 Samy Sultan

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
