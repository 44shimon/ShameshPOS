# Feedback and registration sheet

The POS has a **Send Feedback** form (F3 → F). What people write there is collected in one Google Sheet.
`Code.gs` in this folder is the small script that sits behind that sheet and adds one row for each feedback.

Since version 0.5.3 the same script also keeps the list of stores: one computer of each store sends its
registration (the store's details and the computer's machine ID) to the same address, and the script keeps
one row for each machine in a second tab named **Registrations**.

Column A of both tabs is a tick box named **Delete**: tick it twice and that whole row is deleted (see
[Deleting a row](#deleting-a-row)).

> **If the script behind your sheet is an older one**, replace it, in this order:
>
> 1. Open the sheet, **Extensions → Apps Script**, replace everything in `Code.gs` with the `Code.gs` in this
>    folder, and **Save**.
> 2. **Deploy → Manage deployments** → the pencil → **Version: New version** → **Deploy**. The address stays
>    the same. Open the address in a browser: it must say `"registrations":true,"deleteBox":true`.
> 3. Only then choose **setup** at the top of the editor and click **Run**. It gives the tabs that are already
>    there their **Delete** column; everything in them moves one column to the right.
>
> Deploy before running setup: the version that is deployed is the one that writes the rows, and an older one
> would write them one column off into a tab that already has the new column. A sheet set up before 0.5.3 has
> no Registrations tab yet; until the new script is deployed, the stores' registrations wait on their servers
> (nothing is lost) and arrive by themselves within half an hour afterwards.

This is set up **once**, by whoever should own the sheet. It takes about five minutes and costs nothing.

## Setting it up

1. Sign in to Google with the account that should own the sheet, open <https://sheets.google.com> and make a
   **Blank spreadsheet**. Give it a name, for example *Shmesh POS feedback*.
2. In the spreadsheet's menu choose **Extensions → Apps Script**. A new tab opens with a file named `Code.gs`.
3. Delete everything in that editor, then paste in the whole content of the `Code.gs` in this folder. Click the
   **Save** (disk) button.
4. At the top of the editor there is a list of functions next to **Debug**. Choose **setup** and click **Run**.
   - The first time, Google asks for permission: **Review permissions** → pick your account → on the screen
     "Google hasn't verified this app" click **Advanced** → **Go to … (unsafe)** → **Allow**. This is your own
     script asking for your own permission to write to your spreadsheets.
   - When the log at the bottom says *Execution completed*, look at the spreadsheet: it has two new tabs,
     **Feedback** and **Registrations**, each with its headings in the first row.
5. Click **Deploy → New deployment**. Click the gear beside **Select type** and choose **Web app**. Then:
   - **Execute as:** *Me*
   - **Who has access:** *Anyone* (not "Anyone with Google account": the POS does not sign in to Google)
   - Click **Deploy** and copy the **Web app URL**. It ends in `/exec`.
6. Check it: open that address in a private (incognito) browser window. It must show

   ```
   {"ok":true,"service":"Shmesh POS feedback","registrations":true,"deleteBox":true}
   ```

   If a Google sign-in page appears instead, access is not *Anyone*. Accounts that belong to a company or
   school are sometimes not allowed to choose it; a personal Google account always can.
7. Give the address to the POS (see below) and send a feedback from a register. A row appears in the sheet.

Google's screens change from time to time; if a button is named slightly differently, the choices to look for
are the same: a *web app*, run as *you*, open to *anyone*.

## Giving the address to the POS

- **On one register, to try it:** in `%ProgramData%\ShmeshPOS\appsettings.json` add

  ```json
  "Feedback": { "Url": "https://script.google.com/macros/s/.../exec" }
  ```

  and start the POS again. **Send Feedback** is now in the F3 menu.
- **In every install:** put the address in `FeedbackOptions.DefaultUrl`
  (`src\ShmeshPOS\Services\FeedbackService.cs`) and release a new version. A register's settings file can still
  name another address, or `""` to turn feedback off on that register.

## The columns

| Column | What it is |
|---|---|
| Delete | A tick box. Ticking it twice deletes this row |
| Received | When the row reached the sheet |
| Store | The first line of the store's receipt heading (or `Pos:StoreName`) |
| Register | The register's name |
| User | The name of whoever was logged in |
| Version | The POS version |
| Kind | Problem, Idea or Other |
| Message | What they wrote |
| Phone | Their phone number. The POS does not send feedback without one |
| E-mail | Their e-mail address. The POS does not send feedback without one |
| Written on the register | When it was written. Earlier than *Received* when the register had no internet at the time |
| Id | Made up by the register. It is how the sheet knows a feedback it already has |

You can sort, filter, colour and add your own columns to the right (for example *Status* or *Answered*).
Keep the first twelve columns and the tab's name as they are.

## The Registrations tab

One row for each machine. The script looks the machine ID up: a machine that is not in the tab gets a new row,
and a machine that is there has its row brought up to date.

| Column | What it is |
|---|---|
| Delete | A tick box. Ticking it twice deletes this row |
| First registered | When this machine was first added. Never changed afterwards |
| Last seen | The last time this machine sent its registration: after every start of the POS on it, and when the store's details were changed |
| Machine ID | The computer's ID, like `3F9A-17C2-0B4D-99E1-A2C3-5D7F`. It is how the sheet knows a machine it already has |
| Store | The store's name |
| Address | The store's address, on one line |
| Phone | The store's phone number |
| E-mail | The store's e-mail address |
| Contact | The person to contact |
| Computer | The Windows name of the computer that registered the store |
| Register | The register name given to the POS on that computer |
| Version | The POS version running there when it was last seen |
| Windows | Its Windows version |
| Made from | Which criteria the machine ID was made from: W (Windows' identifier), F (firmware identifier), B (motherboard serial number), D (system disk serial number). R means none could be read and the ID is a made-up one kept on that computer |
| Times seen | How many times this machine has sent its registration |

A store that replaces the computer that registered it, or installs Windows afresh there, appears as a new row with a new machine ID and
the same store details; the old row simply stops being seen. You can sort and filter, and add your own columns
to the right of *Times seen* (for example *Notes*). Keep the first fifteen columns, their order and the tab's
name as they are. Sorting is safe: the script finds a machine by its ID, not by its row.

## Deleting a row

Google Sheets has no buttons inside cells, so the button is a tick box: column A, **Delete**, in both tabs.
It is pressed twice, so that one stray click never deletes anything.

- **Tick the box** of a row. The box unticks itself and a note in the corner of the sheet says which row is
  about to go, with its store's name.
- **Tick the same box again within 30 seconds.** The whole row is deleted, and the note says so.
- Waiting longer, or ticking another row's box in between, starts over: nothing is deleted.
- The script cannot bring a row back. The sheet's own **File → Version history** can.
- **Deleting a machine does not stop its POS.** The sheet decides nothing about a POS. A computer that still
  runs the POS is added again, as a new machine, the next time its POS starts. Deleting is for test rows and for
  machines that are gone.
- A deleted feedback is gone: the register that sent it no longer has it.
- Only a click on one box counts. Pasting over the column, or ticking a box in a tab of your own, deletes
  nothing. Anyone you gave edit rights to the sheet can delete rows this way, as they could by hand.
- If a tick could not delete the row, the note says why (for example, the sheet was busy with a POS at that
  moment); tick twice again.
- A change to this part of the script works as soon as the script is **saved**; it does not need a new
  deployment. (A Yes/No question was tried first. Google stops a script that waits for an answer while a cell
  is being edited, with "Error resuming script execution", so the second tick is the question.)

## Good to know

- **The address is not a secret.** It is inside every installed POS, so anyone who finds it can add rows. The
  script therefore writes only messages shaped like the POS's, cuts every value to a fixed length, never lets a
  value become a formula, and stops at 300 rows a day (`MAX_ROWS_PER_DAY` at the top of the script; a register
  keeps what did not fit and sends it the next day). Read the rows as what someone typed, not as verified fact.
  The same goes for registrations: at most 200 new machines a day are added, and a row says what a computer
  sent, which is not proof of who sent it. Someone who knows a machine's ID could send other details for it.
  The sheet does not decide whether a POS may run: nothing in the POS is locked or unlocked by it.
- **The sheet itself stays private.** Only you (and whoever you share it with) can read it. The address can
  only add rows; it cannot read or change anything.
- **Changing the script later:** after editing, choose **Deploy → Manage deployments**, the pencil, **Version:
  New version**, **Deploy**. The address stays the same. (**New deployment** would make a second address that no
  POS knows.)
- **If rows stop arriving:** in the Apps Script editor, **Executions** (the list icon on the left) shows every
  call and any error. On the register, the POS log says why a feedback was not taken, and the form shows how
  many are still waiting.
- **Registers behind an internet filter** must be allowed to reach `script.google.com` and
  `script.googleusercontent.com`. Until they can, their feedback waits on the register.
