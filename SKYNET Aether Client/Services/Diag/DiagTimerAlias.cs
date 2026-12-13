// plan-A17 S4: RunObserver.cs (linked unmodified, Services\Diag\) uses the bare name `Timer` meaning
// System.Threading.Timer. This project's UseWindowsForms=true (IconExtractor.cs/FilePicker.cs need it)
// brings in an implicit global `using System.Windows.Forms;`, which otherwise makes `Timer` ambiguous
// between System.Threading.Timer and System.Windows.Forms.Timer. One project-wide alias resolves it
// without touching RunObserver.cs.
global using Timer = System.Threading.Timer;
