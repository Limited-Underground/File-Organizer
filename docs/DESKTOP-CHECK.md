# Desktop check: Files page (FO-009)

About 20 minutes on a Windows PC. It checks the two file panes by hand, on a build made from this branch. It uses only disposable folders and a disposable profile, never your real files or your normal File Organizer profile. Nothing on this page copies, moves or deletes anything: the Files page only reads folders.

## Before you start (about 3 minutes)

1. Build the app: `dotnet build FileOrganizer.slnx -c Release` from the repository folder.
2. Make the test folders: `pwsh -NoProfile -File tools\New-DesktopCheckFixtures.ps1`. It prints the folder paths below and the exact launch command.
3. Start the app with the printed launch command. Keep the printed paths at hand to copy and paste.

## Checks

Write Pass, Fail or Blocked in the last column. For a Fail, add one line on what you saw.

| # | Do | Expect | Result |
|---|---|---|---|
| 1 | Launch with the printed command. | The window opens on My PC and shows a card for each drive. No files are looked through in this test run. | |
| 2 | Click Files. | Two panes, Left and Right, each with a path box, Go, Back, Forward, Up, Refresh, Cancel, sort choices and an empty list. Nothing is read yet. | |
| 3 | Paste the Left path into the left path box, press Enter. | Only Left's own items show: folders first, then files, with type, size and UTC modified time. | |
| 4 | Paste the Right path into the right box, click Go. | Right shows its three files and one folder. Left did not change. | |
| 5 | In Left, click `Nested`, press Enter. Then use Open folder on `Level2`. | Each opens. Right stays where it was. | |
| 6 | Select two items in Left (Ctrl+click) and one in Right. | The counts under each path box show 2 selected and 1 selected. | |
| 7 | In Left press Alt+Up, then Backspace with the list focused. | Each goes up one folder. Left's selection clears; Right keeps its selection. | |
| 8 | Sort Left by Name and Right by Size. | Left is A to Z, Right smallest first. Folders stay on top in both. | |
| 9 | Set Right to Descending, then try Modified. | Right re-orders; Left and both selections stay put. | |
| 10 | In Left, open `Nested\Level2\Level3`, then press Up three times. | Back at Left. Up is greyed out only at a drive root such as `D:\`. | |
| 11 | In Left press Alt+Left twice, then Alt+Right once. | Back and forward step through the folders you visited. Right's history, sort and selection did not change. | |
| 12 | Go Back in both panes, then open `Branch B` in Left. | Left's Forward is greyed out; Right's Forward still works. | |
| 13 | Type `not\a\full\path` in Left, press Enter. Then press Ctrl+L and type the Left path again. | A short error shows, the old list stays. Ctrl+L selects the path box. The fix works. | |
| 14 | Paste the Missing path in Left. | "Folder not found." The old list, selection and history still work. | |
| 15 | Paste the Denied path in Left, then use Right. | "Access denied." Right keeps working. | |
| 16 | In Left, find `Link to Right`. Select it and press Enter, then paste its path into the box. | It is labelled Link. Neither opens it; the second shows a short error. | |
| 17 | Open `Empty`, then `Large 5000`. While it loads, press Esc or Cancel, and use Right. Then open it fully. | Empty shows 0 entries. The window never freezes; Right works during the load; the full folder shows 5,000 entries. | |
| 18 | Press F5 in Left. Shrink the window to its smallest, then use Tab to reach every control in both panes. | F5 reads the folder again with the same location. Everything is reachable by keyboard, focus is visible, nothing is cut off. | |
| 19 | Click Inventory, then Files again. | Both panes are exactly as you left them. | |
| 20 | Close the window. Start it again with the same command. | It closes cleanly. On restart My PC shows the drives again and Files starts empty. | |

## Afterwards

Send the results column back (a photo or the filled table is fine). The test folders stay under `D:\LimitedUnderground\Build\fo-desktop-check\`. To remove them, first give back read access to the Denied folder: `icacls "<Denied path>" /remove:d "%USERNAME%"`, then move the dated folder to `D:\LimitedUnderground\Deleted\`.

## Keyboard shortcuts (each acts on the pane that has focus)

| Keys | Action |
|---|---|
| Enter in the path box | Go to the typed folder |
| Enter in the list | Open the selected folder |
| Alt+Left, Alt+Right | Back, Forward |
| Alt+Up, or Backspace in the list | Up one folder |
| F5 | Read the folder again |
| Esc | Stop a folder that is still loading |
| Ctrl+L or Alt+D | Select the path box |

## Known limits of this step

- A folder with more than 10,000 items is refused with a message, not shown in part.
- Network paths, device paths and links or junctions cannot be opened. Links are listed and labelled.
- Hidden and system items are listed.
- Pane locations are not remembered after the app closes.
