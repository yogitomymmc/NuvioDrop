# Screen-edge send

`EdgeDropMonitor` owns a hidden native Windows Forms OLE drop target on a separate STA with its own message loop. It observes mouse state while enabled. The surface appears near the left edge only during a drag originating in Windows Explorer or Desktop. Window move/resize and menu loops are excluded. This does not register a global input hook or leave a permanent window over desktop clicks. Unsupported drag payloads are rejected. Only `FileDrop` with a Copy effect is accepted.

Each monitor uses its own left boundary, including monitors with negative desktop coordinates. The panel fades/slides its content and honors the application's animation preference. Escape, leaving the edge and releasing outside the target dismiss the panel. Disabling the preference or locking Windows disables the target.

Version 0.9.3 renders a compact rounded card beside the drag position. `EdgeDropVisual` supplies a premultiplied-alpha surface, used both by the native window and PNG exports. `EdgeLayeredSurface` retains its native DIB and device context and updates the window with `UpdateLayeredWindow`. The pixels around the card are transparent to pointer input. A narrow edge remains a drop target throughout appearance. The card adds a file count, a short slide/fade, a highlight and a raised file stack when a valid drag enters it. It redraws only while those states change. Native surfaces are validated hidden and, in self-tests, after showing offscreen. Transparency is checked at 100% and 200% DPI.

`EdgeDropPolicy` validates all paths before accepting a batch. It rejects missing files, folders and more than 500 unique paths. Extensions are unrestricted. Source files are never moved or deleted.

`EdgeSendWindow` owns a separate batch, so it leaves the normal Send page's selection untouched. It reads ready recipients from the existing authenticated `Outbox`. One recipient is automatic. Once multiple recipients have appeared, explicit selection remains required even if one disconnects. The request expires after two minutes waiting for a phone or selection. Existing outbox approval, cancellation, timeout, integrity checks and transfer overlays are used. A phone still has to accept the offer before bytes are served.

Network changes, receiver shutdown, locking and cancellation close pending requests. Before starting preparation, the service prevents overlap with another edge request, the normal send page and active inbound/outbound transfers. The outbox validates receiver availability again when the prepared batch is offered.

Run the published application with `--edge-test`. This isolated test runs before the tray-instance mutex, uses its own temporary pairing store and loopback HTTPS receiver, and writes `edge-test-result.txt`. It checks actual automatic offering, receipt of a DOCX-named byte fixture, original preservation, cancellation without a ready phone, and no automatic send when multiple phones are ready. It also checks native OLE target initialization, duplicate paths, monitor bounds and the file count limit. `--transfer-test` exercises the shared transfer protocol. These tests do not emulate physical Bluetooth distance or real Explorer mouse input.

The monitor implements ordinary local file dragging from Explorer. Other file managers and virtual attachments from mail applications are not currently supported.

References are [Windows Forms AllowDrop](https://learn.microsoft.com/en-us/dotnet/api/system.windows.forms.control.allowdrop?view=windowsdesktop-10.0), [nonactivating windows](https://learn.microsoft.com/en-us/dotnet/api/system.windows.forms.form.showwithoutactivation?view=windowsdesktop-10.0) and [GUI thread state](https://learn.microsoft.com/en-us/windows/win32/api/winuser/ns-winuser-guithreadinfo).

Layering and transparent pointer areas follow [UpdateLayeredWindow](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-updatelayeredwindow) and [layered-window hit testing](https://learn.microsoft.com/en-us/windows/win32/winmsg/window-features).
