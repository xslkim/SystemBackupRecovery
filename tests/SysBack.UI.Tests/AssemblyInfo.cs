using Xunit;

// WinForms UI tests create real Win32 HWNDs, share process-wide GDI/TextRenderer caches,
// and assert active focus/bounds; placing all UI tests into a single collection avoids
// concurrent multi-STA GDI measurement and Win32 focus contention.
[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]
