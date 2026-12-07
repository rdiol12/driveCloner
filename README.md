# driveCloner

Windows drive clone / backup / restore tool that also builds a bootable WinPE "rescue USB".

## Rescue USB networking

The rescue environment auto-loads the booted machine's own network drivers (from an installed
Windows on an attached disk) so wired Ethernet comes up on its own. After loading, it checks the
adapter actually got an IP and reports "Network ready (wired x.x.x.x)" or how to fix it.

For PCs with no installed Windows to borrow from (e.g. a bare-metal restore onto an erased disk),
put your network card's driver (its `.inf` tree, any subfolders) in a folder named `net-drivers`
next to `DriveCloner.exe` / `build-winpe.cmd` before building the ISO. Those drivers are injected
into WinPE and also used as a runtime fallback, so the wired line comes up on that hardware.
