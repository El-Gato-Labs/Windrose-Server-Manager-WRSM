# WRSM Uninstall Notes

Stop the WRSM server process before removing files.

Remove:

- `<Windrose server>\wrsm\`
- `<Windrose server>\WindrosePlus\Mods\wrsm\`

Optional user data to back up before deleting `<Windrose server>\wrsm\`:

- `<Windrose server>\wrsm\wrsm.json`
- `<Windrose server>\wrsm\wrsm_data\`

WRSM does not create a Windows Firewall rule. It binds to the local machine only by default.
