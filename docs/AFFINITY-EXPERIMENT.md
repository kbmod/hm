# Interrupt-affinity experiment

The first change on this branch hardens registry rollback; it does not change the affinity planner, RSS or the current list of tweaks. Do not use **Apply all** to test this hypothesis.

## Rollback gate

On Windows, check both the in-app restore path and the generated PowerShell path against a disposable HKCU test key before trying either on real device settings. Cover a value that did not exist, DWORD and QWORD values with their high bits set, a binary affinity mask, a literal subkey containing square brackets, and an attempted write to an unreadable or unwritable test key. Confirm registry type and data after successful restores, including clearing only the value that was originally absent. Confirm a rejected or partial restore is surfaced and the journal remains available. Repeat after restarting before treating device behavior as restored. The cross-platform self-tests check emitted commands and guard logic, not the Windows registry APIs.

## Measure before changing anything

1. Capture a healthy run on Windows with [Windows Performance Recorder](https://learn.microsoft.com/en-us/windows-hardware/test/wpt/built-in-recording-profiles) and [PresentMon](https://github.com/GameTechDev/PresentMon). Keep the game, scene, graphics settings, and frame-generation setting constant between captures. Save frame times for the game's primary swap chain.
2. If the post-disconnect stutter recurs, capture it **before** resetting the adapter or restarting. The previous adapter reset plus reboot did not isolate the cause. If that symptom does not recur, repeat a route with reproducible traversal hitches and consider collecting Disk and File I/O too.
3. In [Windows Performance Analyzer](https://learn.microsoft.com/en-us/windows-hardware/test/wpt/cpu-analysis#dpcisr-interference), check several frame spikes for repeated ISR/DPC activity on logical CPUs serving the relevant game threads. Attribute the work to a driver or device before choosing a candidate; a NIC reset helping once is not attribution.
4. Only if the trace nominates a device, compare Windows defaults against that device alone pinned to one logical processor on one known physical core, leaving the rest of the system alone. Keep RSS unchanged in this first pass. Verify interrupt placement and compare frame-time tails and hitch counts. Restore the original settings, reboot if needed, and repeat the baseline. Test the second SMT sibling and RSS separately if the first comparison warrants it.

The fork's synthetic wake-latency measurements are not gameplay frame-time measurements. No result from this experiment is implied until it is run.
