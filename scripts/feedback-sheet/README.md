# Feedback sheet

The POS has a **Send Feedback** form (F3 → F). What people write there is collected in one Google Sheet.
`Code.gs` in this folder is the small script that sits behind that sheet and adds one row for each feedback.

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
   - When the log at the bottom says *Execution completed*, look at the spreadsheet: it has a new tab named
     **Feedback** with the headings in the first row.
5. Click **Deploy → New deployment**. Click the gear beside **Select type** and choose **Web app**. Then:
   - **Execute as:** *Me*
   - **Who has access:** *Anyone* (not "Anyone with Google account": the POS does not sign in to Google)
   - Click **Deploy** and copy the **Web app URL**. It ends in `/exec`.
6. Check it: open that address in a private (incognito) browser window. It must show

   ```
   {"ok":true,"service":"Shmesh POS feedback"}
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
Keep the first eleven columns and the tab's name as they are.

## Good to know

- **The address is not a secret.** It is inside every installed POS, so anyone who finds it can add rows. The
  script therefore writes only messages shaped like the POS's, cuts every value to a fixed length, never lets a
  value become a formula, and stops at 300 rows a day (`MAX_ROWS_PER_DAY` at the top of the script; a register
  keeps what did not fit and sends it the next day). Read the rows as what someone typed, not as verified fact.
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
