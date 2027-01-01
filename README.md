# Shmesh POS

Touch- and keyboard-friendly point of sale for a small canteen / concession stand.
WPF on .NET 9, MVVM, PostgreSQL through EF Core + Npgsql.

## Solution layout

```
ShmeshPOS.sln
src/ShmeshPOS/
  Models/            Entities (User, Category, Product, Sale, SaleItem, Payment, PaymentMethod, ReceiptSequence)
  Data/              PosDbContext, entity configurations, migrations, start-up initializer/seeder
  Security/          PinHasher (PBKDF2), roles → permissions
  Services/          Authentication, Session, Product catalog, Payment methods, Sale (transactional), receipt numbers
  ViewModels/        MVVM view models (CommunityToolkit.Mvvm)
  Views/             XAML screens and overlays
  Controls/          Reusable controls (numeric keypad)
  Resources/Styles/  Colors and control styles
  Infrastructure/    Options, keyboard routing
src/ShmeshPOS.CardBridge/  Card terminal helper: a small 32-bit .NET Framework 4.8 program the POS starts for each
                     card transaction (the Cardknox SDK only runs that way); includes a simulator
vendor/cardknox/     The Cardknox SDK files (not in source control; see Card terminal)
tests/ShmeshPOS.Tests/  Unit tests + PostgreSQL integration tests
scripts/            Database setup SQL, publish and installer build scripts, icon generator, and the script behind
                     the feedback sheet (feedback-sheet/)
installer/          Inno Setup script for ShmeshPOS-Setup-<version>.exe
```

## First-time setup (development)

1. **Create the database and role.** Edit the password in `scripts/create-database.sql`, then run it as the
   `postgres` superuser (psql or pgAdmin).

2. **Store the connection string** outside source control. In Debug builds, user secrets work:

   ```powershell
   cd src/ShmeshPOS
   dotnet user-secrets set "ConnectionStrings:ShmeshPos" "Host=localhost;Database=shmesh_pos;Username=shmesh_pos;Password=<password>"
   dotnet user-secrets set "Seed:AdminPin" "<4-8 digit PIN>"
   ```

3. **Run:** `dotnet run --project src/ShmeshPOS`. On first start the app applies migrations, seeds payment
   methods, the administrator (from `Seed:AdminPin`) and a sample canteen catalog.

For a windowed session while developing: `$env:SHMESHPOS_Pos__FullScreen = "false"`.

## Configuration on a register

Settings are layered (later wins):

1. `appsettings.json` next to the exe: defaults, **no secrets**
2. `%ProgramData%\ShmeshPOS\appsettings.json`: per-machine settings, including the real connection string.
   Restrict this file's ACL to the POS Windows account and administrators.
3. User secrets (Debug builds only)
4. Environment variables prefixed `SHMESHPOS_`, e.g. `SHMESHPOS_ConnectionStrings__ShmeshPos`

Alternatively omit `Password` from the connection string and use a PostgreSQL
[password file](https://www.postgresql.org/docs/current/libpq-pgpass.html) (`%APPDATA%\postgresql\pgpass.conf`).

| Key | Default | Meaning |
|---|---|---|
| `ConnectionStrings:ShmeshPos` | localhost / shmesh_pos | PostgreSQL connection |
| `Pos:StoreName` | `Shmesh POS` | Shown on the login and sale screens and printed on reports until the store has registered; after that the registered name is used |
| `Pos:TerminalName` | machine name | Stored on each sale |
| `Pos:FullScreen` | `false` | `true`: borderless kiosk window, Alt+F4 blocked, admin exits via F3 → Exit. `false`: normal window |
| `Pos:Culture` | `en-US` | Currency formatting |
| `Pos:MaxFailedLoginAttempts` / `LoginLockoutSeconds` | 5 / 30 | PIN brute-force throttle |
| `Database:AutoMigrate` | `true` | Apply migrations at start-up |
| `Database:BackupBeforeMigrate` | `true` | Back up a database from an older version before updating it; without the backup it is not updated |
| `Seed:AdminPin` | *(empty)* | PIN of the first administrator, used only while the users table is empty |
| `Seed:SampleData` | `false` | Sample categories/products when the catalog is empty (for demos and testing) |
| `Backup:Enabled` | `true` | Daily `pg_dump` backup from this computer; skipped with one warning if `pg_dump.exe` isn't installed |
| `Card:AllowSimulator` | `false` | `true` offers the pretend terminal "Simulator" in Settings, for training and testing. It charges nothing; never turn it on at a register that takes real payments |
| `Card:TerminalTimeoutSeconds` | `120` | How long the terminal waits for the customer's card |
| `Card:BridgeTimeoutSeconds` | `300` | How long the POS waits for any answer before it stops the helper and records the outcome as unknown |
| `Card:BridgePath` | *(empty)* | Full path of `ShmeshPOS.CardBridge.exe` if it is not in the `CardBridge` folder next to the POS |
| `Feedback:Url` | built in | Where **Send Feedback** sends to: the web address of the feedback sheet (must start with `https://`). `""` turns feedback off on this register |
| `Feedback:RetryMinutes` | `15` | How often feedback that could not be sent is tried again |
| `Registration:Url` | built in | Where the store's registration is sent: the same web address as the feedback sheet. `""` turns registration off on this computer: nothing is asked and nothing is sent |
| `Registration:RetryMinutes` | `30` | How often a registration that has not reached the sheet is tried again, and changed store details are looked for |
| `Registration:Server` | *(not set)* | Not set: the store is registered by whichever of its computers starts first, and the database remembers which. `true`: this computer takes the registration over (after that computer was replaced). `false`: this computer never asks for the store's details and never sends them |

Logs: `%ProgramData%\ShmeshPOS\logs\shmeshpos-YYYYMMDD.log` (60 days kept). PINs are never logged.

**Network:** PostgreSQL should listen only on the store's local network. Restrict `listen_addresses` and
`pg_hba.conf` to the register subnet, and never port-forward 5432 to the internet.

## Login and the main screen

- **Login:** tap your name under *Who's working?*, then type your PIN on the keypad (or keyboard) and press
  LOGIN / Enter. The PIN is checked against the chosen user only; five wrong PINs lock the register for 30 seconds.
- **Main screen:** the register shows up to **10 products as big buttons** (2 across, 5 down, in the right 35% of the screen). Choose them in
  Administration > Products by ticking **Show on main screen** (the 11th is refused); *Button Order* sets
  their order. Every other product is found by typing in the search box or scanning its barcode.

## Using the POS

| Key | Action |
|---|---|
| F2 | Focus search (clears it) |
| F3 | Menu (↑/↓ + Enter, or the number or letter beside the item; Esc closes) |
| F4 | Customer: attach a customer to the sale, or take a payment on their account |
| F6 | Discount on the selected item or the whole sale (administrators) |
| F8 | Payment |
| Enter | In search: add exact code/SKU/barcode match, else top result. In payment: complete |
| Esc | Close overlay / clear search |
| Delete | Remove selected line (when the search box is empty) |
| + / − | Change selected line quantity (when the search box is empty) |
| ↑ / ↓ | Select cart line |

## Hold, retrieve, returns and the cash drawer

- **Hold Sale (F3 → 2):** parks the current sale (items, prices and customer) with an optional note such as a
  name or table number, and clears the register for the next customer. Held sales are shared by all registers.
- **Retrieve Sale (F3 → 3):** lists held sales (note, items, total, who held it and where). Retrieve puts it
  back in the cart; each held sale can only be retrieved once, even if two registers try at the same moment.
  The register must be empty first.
- **Returns (F3 → 6, administrators):** scan or type the receipt number, choose how many of each item come
  back ("Return Everything" for a full refund), choose how the money goes back (the original payment method
  is offered first; *Charge to Account* credits the customer's account when the sale had one), add a reason,
  then **Refund**. Nothing can be returned twice: quantities are checked against earlier refunds while the
  sale is locked. Returning the last of a line gives back exactly what was charged, including tax.
  Refund numbers are the receipt number plus `-R1`, `-R2`, … A refund slip can be printed.
- **Reports** show refunds on the day they happen, **net sales** (sales − refunds), and take cash refunds out
  of the expected drawer cash.
- **Cash drawer:** if a drawer is plugged into the receipt printer (Administration → Settings, "A cash drawer is
  plugged into this printer"), it opens for cash sales and cash refunds, and from **F3 → 5 Open Drawer**
  ("no sale"). Every opening is logged with who and why. "Open Drawer Now" in Settings tests the cable.
  The signal is the standard ESC/POS pulse (Epson, Star, Bixolon and compatibles), sent straight to the
  printer as its own small job with nothing to print (as `RAW`, or `XPS_PASS` for version 4 / XPS printer
  drivers; the log shows which). If a blank slip still comes out with each opening, the printer's Windows
  driver is feeding or cutting for every job: change that in the printer's Printing preferences.

## Shifts, discounts, split payments and stock

- **Shifts (F3 → 4):** each register runs its own shift. After login a cashier or administrator is offered
  **Open Shift**: count the opening float into the drawer and enter it. Payment needs an open shift; pressing
  Pay without one opens it first. **Close Shift** (the cart must be empty) asks for the cash counted in the
  drawer and shows **expected** (float + cash sales after change + cash paid onto accounts − cash refunds),
  **counted**, and **over/short**, with a printable shift report. The top bar shows "Shift since …".
- **Discounts (F6 or the Discount button, administrators):** a percentage or an amount off the selected item,
  or off the whole sale. Discounts come off before tax; a whole-sale discount is spread over the lines to the
  cent, so returns give back exactly what was paid. They show under each line and above the subtotal, print on
  the receipt and appear in Reports. Held sales keep their discounts; a cashier retrieving one gets full prices.
- **Split payments:** in the payment screen, enter less than is due to take that amount as one part (e.g. $20
  cash), then pay the rest by another method. Only cash can give change. Nothing is saved until the parts cover
  the total; all parts are saved in the sale's single transaction.
- **Stock (Administration → Products):** tick **Track stock** and save, then use **Receive Delivery** (adds to
  what is on hand) or **Set Counted Qty** (replaces it with a shelf count; the difference is recorded). Sales
  take stock out and returns put it back. Set a **low-stock alert** level; low items show in red in the list,
  the count of them shows above it, and typing `low` in the search box lists them. Every change is kept in the
  product's **stock history**. Stock can go below zero if more is sold than was counted; sales are never blocked.

## Card terminal (Cardknox)

With card payments turned on, choosing a card on the payment screen charges the card through Cardknox (Sola),
and the sale is saved only when the charge is approved. With them off (the default), cards are taken on a
separate terminal and only recorded in the POS, as before.

Each register reads the card in one of two ways (**How the card is read** in Settings):

- **On a card terminal:** the customer taps, inserts or swipes on the terminal.
- **On Cardknox's payment screen** (since 0.4.1): no terminal. Pressing CHARGE opens Cardknox's own payment
  window on the register, with the amount filled in, and the card is typed there or swiped on a USB swiper
  (the kind that types like a keyboard). That window sends the card straight to Cardknox; the POS never sees
  or stores the number this way either. A tapped or inserted card needs a terminal.

> **Not yet tried with a real key.** This was built against the Cardknox SDK and tested with the built-in
> simulator. Cardknox checks the key before it shows its payment screen, so that screen could not be opened
> during development either: with a made-up key Cardknox answers "Specified Key Not Found" and nothing opens
> (that much was run for real, and so was the key test). Before taking real payments, test with a Cardknox
> **sandbox key**: a sale, a decline, a cancel (Esc at a terminal; closing Cardknox's screen), a part payment,
> a void (cancel after charging), a partial return and a full return, and check each one in the Cardknox
> portal. With the payment screen, also try a swipe on the USB swiper and leaving the screen open untouched
> for five minutes.

**Setting up a register** (Administration → Settings → *Card terminal*; each register has its own settings):

1. For a terminal: install its Windows driver (for a Verifone terminal on USB, the Verifone driver from
   Cardknox) and plug the terminal in. For Cardknox's payment screen nothing is installed; a USB swiper needs
   no driver. .NET Framework 4.8 is needed; Windows 10 (1903 and later) and Windows 11 include it.
2. Choose **how the card is read**. For a terminal, choose the **terminal model** (the list holds the common
   ones; any name the Cardknox SDK knows can be typed, e.g. `Verifone_P400.4`) and the **connection**: USB
   found automatically, a COM port (as shown in Windows Device Manager), or the terminal's IP address on the
   store network. Cardknox's payment screen has nothing more to set.
3. Paste the **Cardknox key** (xKey) and press Save. It is encrypted with Windows data protection for the
   Windows account that runs the POS and kept in that account's own profile
   (`%LocalAppData%\ShmeshPOS\card\card-terminal.key`), so another Windows account on the same computer can
   neither read it nor put a different key in its place. It is never in the database, in backups or in the
   log, and it is not shown again (only its last four characters). Each register needs it entered once; if
   the POS is also run under a second Windows account on that computer, once more for that account. A sandbox
   key charges nothing; the live key charges real cards.
4. Press **Test Terminal**: it checks the key with Cardknox and shows a message on the terminal, using what is
   on the screen. It charges nothing. (With Cardknox's payment screen the button reads **Test Key** and only
   checks the key.) Then tick **Take card payments through Cardknox on this register** and Save.

**At the register:**

- **Paying:** choose the card method; the button reads **CHARGE $x.xx**. The customer taps, inserts or swipes;
  the screen shows what the terminal reports, and **Esc** (or the button) cancels the wait. Approved: the sale is
  saved and the receipt shows the card type, last four digits, how the card was read, the approval code and the
  reference number. Declined or cancelled: nothing is saved and the reason is shown.
- **Paying on Cardknox's payment screen:** CHARGE opens Cardknox's window on top of the POS, with the keyboard
  in it. Type the card, or swipe it. The amount cannot be changed there and the window has no menu. It closes
  by itself when the card is approved or declined; closing it without paying charges nothing. The POS asks
  the window to close by itself after four minutes; one that is still open after five is stopped by the POS,
  and because nobody can then say what it did, that charge is listed for an administrator as "may have been
  charged". While the window is open the POS ignores every key except Esc, so a swipe that lands in the POS
  and not in Cardknox's window is thrown away and never shown or kept.
- **Part payments** work as before: enter less than is due to charge that amount, then pay the rest another
  way. A card part is charged at once, so removing it (✕) or cancelling the payment **takes the money back**
  first (a void while the day's batch is open, otherwise a refund). A sale can have at most 10 parts, and the
  screen refuses an eleventh before anything is charged. Cancelling also names any part that was taken on
  another device (a gift card, a second card machine): that one has to be reversed by hand.
- **Account payments (F4)** by card are charged the same way; if the payment cannot then be recorded, the
  charge is taken back automatically.
- **Returns:** when the sale's card was charged through the POS, choosing the card method sends the money
  **back to that card**; the card itself is not needed. Returning the whole sale voids the charge if it has not
  settled; anything else is a refund of the amount. More than what is left on that card is refused. A card that
  was taken on a separate terminal is still refunded there by hand, and so is any card on a register that only
  records cards (terminal off, no key saved): the Returns screen says which it is. A register that has the key
  refunds through the POS even with its terminal off.

**What is kept and what needs checking.** Every attempt is written to the `card_transactions` table before it
is sent and updated with the answer (approved, declined, failed), with the cashier, register, amount, card type,
last four digits, approval code and Cardknox reference number. The POS never stores or shows a card number:
all it receives from Cardknox is the masked one (for example `4xxxxxxxxxxx1111`).

Two things can leave a charge without a sale: the sale could not be saved after the card was approved and the
cashier left the payment screen, or no answer came back from the terminal at all (power cut, crash, timeout,
a connection lost after the request went out), so nobody knows whether the card was charged. Both are listed
under **Card payments to check** in Settings, and an administrator is told at login. **Take Back** gives an
approved charge back to the card; a charge with no answer has to be looked up in the Cardknox portal (by
amount and time) and then **Mark as Checked**. A cashier who sees "the card MAY have been charged" must not
charge the card again before that is checked.

The same can happen to money going **back** to a card: a take-back or a return's refund that got no answer.
Until an administrator has settled it, the POS sends nothing more to that card and does not let that charge
pay for a sale (the payment screen takes the part off and says so). The line shows the reference number to look
up in the Cardknox portal and two buttons: **The Money Went Back** (the POS counts it as refunded) or **It Did
Not Go Back** (the charge can be taken back, or the refund sent, again).

If a return cannot be saved after the money went back to the card, the cashier is told to press REFUND again:
the POS finds the refund that already went through and saves the return with it, so the card is never
refunded twice for the same return. (Marking that line as checked instead tells the POS the return was
recorded some other way.)

**The Cardknox SDK files.** The helper is built against `PaymentEngine.dll`, `xCore.dll`, `xCore.Forms.dll`,
`IDTechSDK.dll`, `IDTechSDK_RemoteClientModel.dll`, `Newtonsoft.Json.dll` and `NLog.dll` from Cardknox's
*PaymentForm* download, placed in `vendor\cardknox\`. They are Cardknox's, so they are not in this repository;
without them the solution still builds and everything except the real terminal works (the build prints a
warning, and the helper answers "built without the Cardknox SDK"). `scripts\publish.ps1` and the installer
copy them into the `CardBridge` folder next to the POS. **Ask Cardknox before distributing them** (for example
in an installer attached to a public release). Cardknox's own `paymentengine.setting` file is not used, and
must never be put in source control: it holds the merchant's key.

**Trying it without a terminal:** set `"Card": { "AllowSimulator": true }` in the register's settings file,
choose the model **Simulator** and turn the terminal on. Amounts ending in `.01` are declined, `.02` fail,
`.03` wait 20 seconds (to try Cancel), and `.04` and `.05` give no answer (to try the "may have been charged"
path; `.05` does the same for a refund or take-back of that amount). Receipts say `TEST - NO CARD WAS CHARGED`.

## Reports (F3 → 7, administrators)

- Pick **Today / Yesterday / This Week / This Month** or any From–To dates.
- **Summary:** total sales, number of sales, average sale, items sold, tax; totals by payment method and
  by cashier; top items; customer-account charges and payments; and the **cash expected in the drawer**
  (cash sales + cash paid onto accounts; add your opening float). A one-day period is the **end-of-day
  report**, shown as it will print; **Print Report** sends it to the receipt printer.
- **Sales:** every sale in the period with time, cashier, customer and payment; click one to see its receipt
  and **Reprint Receipt**.
- **Add Customer** (since 0.5.2): a sale that was rung up without a customer can be given one afterwards. Click
  the sale, press **Add Customer**, find the customer by name, account number or phone, and press **Choose**.
  The sale's row and its receipt show the customer at once, and a reprint names them.
  - Only who the sale was made to changes. Nothing is charged, no account balance moves, and the sale's
    amounts and payments stay as they were: the sale remains paid the way it was paid.
  - A sale that has a customer shows **Change Customer** instead, for a customer picked by mistake.
  - A sale that was charged to an account, or refunded to one, keeps its customer: that account's history
    points at the sale. The button is grey and the reason is written above it.
  - Once a sale has a customer, a return of it can be refunded to that customer's account (Returns), the same
    as for a customer added at the register.
  - A refund to an account goes to the customer the Returns screen showed. If the sale's customer was changed
    here after the receipt was looked up there, the refund is refused with nothing refunded, and the cashier
    looks the receipt up again (since 0.5.5; before that it went to the new customer without a word).
  - Every change is written to the log with the receipt number, the customer and the user.
- **Shifts:** every shift opened in the period, per register, with float, expected and counted cash and
  over/short (short in red). Click one to see its report and **Print Shift Report**. An open shift shows its
  figures so far.
- Figures come from the saved sales (names and prices as they were when sold). Account payments are not
  sales, so they appear under Customer accounts and in the cash drawer, not in total sales.

## Receipts and printing

- After each sale the Sale Complete message has **Print Receipt** (Enter/Esc still mean Next Customer).
  With **automatic printing** on, the receipt prints straight away and the button reprints it.
- Administration → Settings: receipt **picture** (store logo, printed above the header; PNG, JPG, BMP or GIF,
  shrunk to fit the paper and kept in the database), **header** (store name, address, phone) and **footer**,
  shared by all registers; this register's **receipt printer** (any installed Windows printer; install the printer's
  Windows driver first, e.g. Epson TM-series or Star TSP) and **automatic printing**; **Print Test Receipt**.
- Receipts are 42-column text for 80 mm paper, printed as one continuous page so roll printers cut once.

## Backups and restore

- The POS makes a full backup (`pg_dump`, custom format) **once a day** while it runs, to
  `%ProgramData%\ShmeshPOS\backups\shmesh_pos_YYYYMMDD_HHMMSS.backup`, and deletes backups older than 30 days.
  Administration → Settings shows the last backup and has **Back Up Now**.
- A backup is also made automatically **before every bulk change and before every software update**; if it
  fails, the change or update does not happen.
- **Upgrades are backed up twice.** The installer backs up an existing database before it stops the database
  service or replaces any file (`shmesh_pos_<date>_<time>_before-update.backup`, checked by reading it back);
  if that fails, setup stops and the old version keeps working. Then the first start of the new version backs
  the database up again before it changes any table, and leaves it untouched if it cannot.
- `pg_dump.exe` is found automatically under `C:\Program Files\PostgreSQL\<version>\bin`; install the
  PostgreSQL command-line tools on the computer that should make backups (normally the server). A computer
  without them logs one warning at start-up and makes no automatic backups. The installer turns the daily backup
  on only when the database is on the same computer; elsewhere set `"Backup": { "Enabled": true }` yourself.
  Settings: `Backup:Enabled`, `Backup:Folder`, `Backup:KeepDays`, `Backup:PgDumpPath`.
- **Copy backups off the machine** (USB drive, another PC, cloud folder); a backup on the same disk doesn't
  survive a disk failure.
- **Restore** (administrator, with every register closed):

  ```powershell
  # Installer's database server: the tools are in C:\Program Files\ShmeshPOS\pgsql\bin, and the port and
  # superuser password are in C:\ProgramData\ShmeshPOS\database-admin.txt (add -p <port> if it isn't 5432).
  # into a new database first, to check it:
  & "C:\Program Files\PostgreSQL\18\bin\createdb.exe" -U postgres -O shmesh_pos shmesh_pos_restored
  & "C:\Program Files\PostgreSQL\18\bin\pg_restore.exe" -U postgres -d shmesh_pos_restored --no-owner --role=shmesh_pos "C:\ProgramData\ShmeshPOS\backups\shmesh_pos_20260925_055959.backup"
  # then point the registers' connection string at shmesh_pos_restored (or rename the databases).
  ```

## Installing on a register

The installer contains everything a clean Windows 10/11 (64-bit) computer needs: the self-contained app (no .NET
install), and for the database server PostgreSQL 18 and the Microsoft Visual C++ runtime.

1. **Build the installer** on the development PC: `.\scripts\build-installer.ps1`. It runs the tests, publishes the
   app, downloads PostgreSQL and the Visual C++ runtime once into `publish\deps` (checked against pinned SHA-256
   hashes) and creates `publish\installer\ShmeshPOS-Setup-<version>.exe`. It needs Inno Setup 6:
   `winget install --id JRSoftware.InnoSetup -e --source winget --scope user`.
   To try it on a clean Windows first, run `.\scripts\test-in-sandbox.ps1`: it opens Windows Sandbox with the
   installer on its desktop (turn Sandbox on once as administrator with
   `Enable-WindowsOptionalFeature -Online -FeatureName Containers-DisposableClientVM -All`, then restart).
2. **Database server first** (the only computer for a single register, or the main computer): run the installer
   as an administrator and choose **Database server**. It installs PostgreSQL as the Windows service
   `ShmeshPOS-Database` (data in `%ProgramData%\ShmeshPOS\pgdata`, port 5432 or the next free one), creates the
   database and its login with random passwords, and connects Shmesh POS to it. Tick **Let other registers on the
   store network connect** if there will be more registers: it opens the port in Windows Firewall (private and
   domain networks only) and allows logins from the local subnet. The server name, port and passwords are saved in
   `%ProgramData%\ShmeshPOS\database-admin.txt`, which only administrators can open.
3. **Other registers:** run the installer and choose **Register only**, then enter the server name, port and
   register password from `database-admin.txt`.

   On both, the installer also asks for:
   - the **register name** (printed on receipts, e.g. `REGISTER-1`) and the store name;
   - **new database only:** a 4–8 digit PIN for the first administrator (leave blank on the other registers);
   - **full screen** (kiosk mode); for demo/training databases only, **sample products**; and whether this computer
     makes the **daily backup** (ticked on the database server, which has `pg_dump`);
   - the **Windows account** that runs the POS. The settings file holds the database password, so only that
     account, administrators and SYSTEM can read it. Enter `Users` to allow every local user.

   It installs to `C:\Program Files\ShmeshPOS`, adds Start menu (and optionally desktop and start-at-logon)
   shortcuts, and writes `%ProgramData%\ShmeshPOS\appsettings.json`. Database setup is logged to
   `%ProgramData%\ShmeshPOS\logs\setup-database.log`.
4. **Start** Shmesh POS. The first start creates the tables. Log in with the PIN from the installer, change it in
   Administration → Users, add real users, products and customers (or import them), and choose the 10
   main-screen items.
5. **Printer:** install the receipt printer's Windows driver, then pick it in Administration → Settings.

**Updating:** use **Administration → Settings → Software update** (below), or run the new installer by hand. It
closes Shmesh POS, stops and updates the database service, keeps the settings and the database (unless you tick
"Change settings"; even then the database and its password are kept), and database changes are applied
automatically at the next start.

What the installer and the POS do to keep the data safe during an update:

- Setup shows the installed version and the one it updates to. It **refuses to install an older version over a
  newer one**, because the database has already been updated for the newer one.
- On the main computer, setup **backs up the database first** (see Backups). No backup, no update; the log is
  `%ProgramData%\ShmeshPOS\logs\setup-database.log`.
- The new version backs up again before it updates the database's tables. **Update the main computer first and
  start Shmesh POS there once.** A register without the database tools never updates the database itself: it
  shows a message and waits (Retry) until the main computer has done it.
- Setup also refuses a PostgreSQL version that cannot open the existing data folder.

### Updating from inside the POS (Administration → Settings → Software update)

- **Check for Updates** shows the installed version and looks up the newest release on GitHub
  (`Update:ReleasesUrl`, by default the latest release of `44shimon/ShameshPOS`). Nothing is ever downloaded or
  installed by itself: an administrator has to press **Update to x.y.z Now** and confirm.
- **Update Now** downloads the installer, checks it against the size and SHA-256 that GitHub publishes for the
  release, **backs up the database**, and only then starts the installer. Windows asks for an administrator's
  permission; the installer closes the POS, installs, and starts the POS again. If the download is damaged or
  the backup fails, nothing is installed.
- It is refused while a sale is in progress on that register, and for cashiers.
- **Each computer is updated separately, the main computer (database server) first.** A register without the
  database tools cannot make the backup itself, so it updates only when another computer has made a backup in
  the last 24 hours (`Update:BackupMaxAgeHours`); updating the main computer first does exactly that.
- **Publishing an update:** raise `<Version>` in `src/ShmeshPOS/ShmeshPOS.csproj`, run
  `.\scripts\build-installer.ps1`, and create a GitHub release tagged `v<version>` with
  `ShmeshPOS-Setup-<version>.exe` attached. Registers see it the next time someone presses Check for Updates.

**Uninstalling** (Settings → Apps) removes the program and the `ShmeshPOS-Database` service but keeps
`%ProgramData%\ShmeshPOS` (settings, logs, backups and the database itself). Installing again as Database server
reuses that database.

**Using your own PostgreSQL server** instead: install PostgreSQL, run `scripts/create-database.sql` with a strong
password, allow the registers in `pg_hba.conf`, and install every computer as **Register only**.

**Without the installer:** `.\scripts\publish.ps1` creates `publish\ShmeshPOS\`; copy it to the register, copy
`register-appsettings.example.json` to `%ProgramData%\ShmeshPOS\appsettings.json`, fill it in and restrict its
permissions by hand.

## Feedback (F3 → F Send Feedback)

Everyone who is logged in can tell the makers of the POS what is not working or what would make it better:
**F3 → F**, choose *A problem*, *An idea* or *Something else*, write the message (Enter starts a new line; up
to 2,000 characters), give a phone number and an e-mail address, and press **Send Feedback** (or Ctrl+Enter).
The phone number and the e-mail address are both required, so that every feedback can be answered: the
button stays grey, and the form says what is still needed, until the message and both of them are filled in.

The phone number has to be one that a telephone can have (since 0.5.1). It is taken as a US number: ten
digits with the area code (a 1 in front is fine), where the area code and the three digits after it each start
with 2 to 9, the area code is not a service number such as 411 or 911, and the ten digits are not one digit or
one pair of digits repeated. So `1212121212`, `000-000-0000`, `123-456-7890` and `222-222-2222` are not
accepted, and neither is a number with words beside it. An extension can follow the number (`x12`, `ext. 12`,
`#12`). A number in another country is written with `+` and the country code (`+972 50-555-0100`). The POS
cannot know whether the number is really the writer's; it only keeps out the ones that cannot be anyone's.

- **What is sent:** the message, its kind, the phone number, the e-mail address, the store's name (the registered name; for a
  store that has not registered, the first line of the receipt heading, or `Pos:StoreName`), the register's name, the user's name, the POS version and when it was written.
  Nothing about sales, customers or cards is sent, and the words are not written to the log.
- **Where it goes:** one Google Sheet, one row for each feedback. The script behind the sheet and the one-time
  setup are in [`scripts\feedback-sheet`](scripts/feedback-sheet/README.md).
- **Without internet:** the feedback is kept on the register (`%LocalAppData%\ShmeshPOS\feedback`, in the
  Windows profile of the account that runs the POS) and sent by itself: a minute after the POS starts, and then
  every 15 minutes while it runs. The writer is told which of the two happened. Every feedback carries an id
  and the sheet ignores one it already has, so nothing arrives twice. When 100 are waiting, the register is
  clearly not getting through and new feedback is refused with that explanation.
- **The address** of the sheet's web app is built in (`FeedbackOptions.DefaultUrl`). A register's
  `appsettings.json` can name another one with `Feedback:Url`, or `""` to take **Send Feedback** out of the
  menu on that register. Registers behind an internet filter must be allowed to reach `script.google.com` and
  `script.googleusercontent.com`.

## Registering the store (since 0.5.3)

Every store that runs Shmesh POS tells the makers whose store it is, once.

- **When it is asked.** A store is registered once, and its database remembers it. While the database has no
  store details, the POS shows **Register this store** before the login screen, on whichever of the store's
  computers starts first, and asks for the store's name, address, phone number, e-mail address and a person to
  contact. All five are needed, the phone number and e-mail address are checked the same way as on the
  feedback form, and the form says what is still missing. There is no way past the screen into the POS without
  filling it in; **Exit** closes the POS, which asks again the next time it starts. Once the details are in
  the database no computer of the store asks again: they all read them from there. (Version 0.5.3 asked only
  on the computer that holds the database, so a store whose database is on a computer without the POS was
  never asked.) When a store is updated, **update its main computer first**, so that the form comes up there
  and not in front of a cashier.
- **Which computer registers.** The first computer that sends the registration is put on record in the
  database (`registration.machine` in the store settings), and it alone sends from then on, so the sheet has
  one row for the store. In an ordinary store that is the main computer, which is set up first. If that
  computer is replaced, set `Registration:Server` to `true` in the new one's
  `%ProgramData%\ShmeshPOS\appsettings.json`: it takes the registration over, and the sheet gets a row for the
  new machine. A store registered by version 0.5.3 stays with the computer the sheet confirmed.
- **Where the details are used.** They are kept once, in the database, for every register. The store's name is
  what the window title, the login screen, the sale screen and the reports show. A receipt heading the store
  has not written itself is made from the name, address and phone number (a heading saved in Settings stays
  as it is). Feedback carries the registered name, and the feedback form starts with the store's phone number
  and e-mail address filled in.
- **Changing them.** An administrator changes the details in **Administration → Settings → Store details**,
  on any register. The card also shows this computer's machine ID and whether the registration has arrived.
- **The machine ID.** Each computer gets an ID like `3F9A-17C2-0B4D-99E1-A2C3-5D7F`. It is a fingerprint made
  from a combination of criteria: the identifier Windows gave the installation, the identifier in the
  computer's firmware, the motherboard's serial number and the serial number of the system disk. Only the
  fingerprint leaves the computer; the serial numbers themselves are never sent, logged or stored. Reinstalling
  the POS gives the same ID. One replaced part (a new disk, or a new motherboard, which holds two of the four)
  or values Windows will not give on some day do not change it. Two parts replaced at once, Windows installed
  afresh, or another computer, is a new machine. A computer that gives
  none of the four (some virtual machines) gets a made-up ID kept in `%ProgramData%\ShmeshPOS\machine-id.json`.
- **What is sent, and where.** The store's details, the machine ID and which criteria it was made from, the
  computer's name, the register's name, the Windows version and the POS version go to the **Registrations**
  tab of the same Google Sheet that collects feedback (see [`scripts\feedback-sheet`](scripts/feedback-sheet/README.md)).
  Nothing about sales, customers, users or cards is sent. The sheet compares the machine ID with the ones it
  has: a machine it does not know gets a new row, and a machine it knows has its row brought up to date. The
  registering computer sends once after every start (so the sheet shows the version in use and when the
  machine was last seen) and again when the details were changed, on any register.
- **It never stops a sale.** No answer from the sheet locks or unlocks anything. Without internet, or while
  the sheet's script does not take registrations yet, the details are saved and the POS opens; the registering
  computer sends them again half a minute after each start and then every 30 minutes until the sheet has them.

## Customer accounts

Customers can have a charge account: purchases are charged to the account and paid off later.

- **At the register:** press **F4** (or "+ Add customer"), find the customer by name, account number or
  phone, and choose **Add to Sale**. At payment, **Charge to Account** is offered only when a customer is
  attached, and is refused if the charge would take the balance over the customer's credit limit.
- **Paying off:** F4 → **Take Payment** records cash/card/other paid towards the balance.
- **Credit limit:** the most a customer may owe. Each customer uses the store default
  (Administration → Settings, initially $50.00) unless they have their own limit. A limit of 0.00 stops charging.
- **Administration → Customers:** create/edit customers with name, phone, address, email and notes (account
  numbers are assigned automatically from 1001 if left blank), set limits, close accounts, see the account history, and make reasoned balance adjustments.
- Every charge, payment and adjustment is a row in `customer_transactions` with the balance it left, the user
  and the terminal, so the balance always equals the sum of the history. Charges lock the customer row inside
  the sale transaction, so two registers can't both spend the same available credit.
- Account payments are not sales. End-of-day cash totals (phase 5) must include them from `customer_transactions`.

## Importing lists (Administration → Products / Customers → Import…)

Import items and customers from **Excel (.xlsx, .xls) or CSV**. The first row must hold column headings;
common names are recognised (e.g. *Item / Description / Product* for the name, *Retail* for price,
*Dept* for category, *PLU* for code, *UPC / EAN* for barcode, *First Name + Last Name*, *Acct*, *Mobile*,
*Owes*). "Save Template…" writes a ready-made CSV with the expected headings.

Nothing is written until you confirm the **preview**, which shows how each column was matched and what
every row will do: **New**, **Update** (with the exact changes), **Unchanged**, or **Problem** (with the
reason; these rows are skipped). The import then runs in one transaction.

- **Products** are matched by code, SKU or barcode, then by name. New products need a name and price;
  missing categories are created; products without a category go to "Uncategorized". Tax accepts
  `8.875`, `8.875%` or `0.08875`. If a code matches an existing product with a *different* name, the preview
  flags it as a **RENAME**. Check this when your codes may overlap the sample products (101–127).
- **Customers** are matched by account number, or by name when the file has none. Blank account numbers are
  assigned automatically. A *Balance* column becomes the **opening balance of new customers** (recorded in
  their history); existing customers' balances are never changed by an import.
- Importing the same file twice changes nothing the second time.
- Tip: format barcode/code columns as **Text** in Excel so leading zeros are kept. If Excel has already turned
  a code, barcode or account number into a number (`049000000443` saved as `49000000443`, or a long barcode saved
  as `4.00638E+12`), the preview says so: a record that is otherwise recognised keeps the code it has, and a row
  that cannot be told apart safely is a **Problem** instead of becoming a second copy.

## Changing many products or customers at once

Two ways, both in Administration → Products and → Customers:

- **Tick rows, then Change Ticked…** Tick the box on each row (or **Tick All Shown** after filtering; ticks are
  kept while you change the filter), then choose what to change. Everything left unticked in the window stays as
  it is on each record.
  - Products: category, price (set one price, or raise/lower every price by a percentage, rounded to the cent),
    tax rate, enabled/disabled.
  - Customers: credit limit (one amount, or back to the store default), account open/closed.

  A confirmation lists the changes and how many records they apply to. **The database is backed up first; if the
  backup cannot be made, nothing is changed.** The backup needs the database tools, so do bulk changes on the main
  computer. All records are saved together, and each change is written to the log. The records are read again
  after the backup and locked while they are saved, so a percentage is applied to the price a product has at that
  moment, including a price another register saved while the backup was running.
- **Export…** saves the rows currently shown as a CSV file with the same headings Import understands. Edit it in
  Excel, save, and bring it back with **Import…**, which previews every change before saving. An export imported
  back unedited changes nothing.
  - Codes, SKUs, barcodes, account numbers, phone numbers and tax rates are written as text cells (`="049000000443"`
    in the file), so Excel keeps leading zeros, long barcodes and rates such as 8.875% exactly as they are.
  - The customer file shows each balance under **Balance (not imported)**. It is there to read: Import never
    takes that column, so a row whose account number you change becomes a new customer who owes nothing, not a
    second copy of the debt. Use *Adjust balance* to change what a customer owes.

## Administration (F3 → 8)

Administrators manage the register from **F3 → Administration**; the register (and any sale in progress)
is restored with **Esc / Back to Register**, and product changes appear immediately.

- **Products:** name, category, price, tax rate (%), product code, SKU, barcode (scan into the field),
  button order, available for sale. Code, SKU and barcode are unique across all products because they share
  the search/scan lookup. Products are disabled, never deleted, so sales history stays intact.
- **Categories:** name, tile color, button order, shown on register. Hiding a category hides its products.
- **Users:** display name, username, role, can log in, PIN (entered twice, masked). PINs must be unique
  (login is PIN-only) and easy PINs such as 1111 or 1234 are refused. You cannot demote or disable your own
  account, and the last active administrator cannot be removed.

Every change is permission-checked in the service layer and written to the log with who made it and what
changed (e.g. `Admin 1 updated product 1: Price 2.00 → 2.25`). PINs are never logged.

Barcode scanners in keyboard-wedge mode work out of the box: the search box keeps focus, and the scanner's
trailing Enter adds the matching product.

## Design notes

- **Money** is `decimal` everywhere (`numeric` in PostgreSQL). Prices are tax exclusive; tax is rounded per
  line, half away from zero. `SaleCalculator` is shared by the cart display and the sale service.
- **Completing a sale** is one PostgreSQL transaction: receipt number, sale, lines and payment. Any failure
  rolls back everything, including the receipt number.
- **Receipt numbers** (`2026-000001`) come from a per-year counter row updated with
  `INSERT … ON CONFLICT DO UPDATE … RETURNING` inside the sale transaction. The row lock serialises
  concurrent registers, and the numbers are unique and gap-free. They are independent of the sale's primary key.
- **Sale lines** snapshot product name, price and tax rate.
- **PINs** are hashed with PBKDF2-HMAC-SHA256 (150k iterations, random salt). Login is PIN-only, so each
  user's PIN must be unique (enforce this when user management is added). Short PINs are guessable offline
  if the database leaks. The real protection is keeping the database private.
- **Authorisation** checks permissions, not roles (`Security/RolePermissions.cs`), so new roles are a one-line change.
- **Catalog** is loaded into memory at each login; search never touches the database.
- **Stock** changes only through `stock_movements` rows (sale, refund, delivery, count), written in the same
  transaction as the sale or refund. Product rows are locked `FOR UPDATE` in id order, so two registers selling
  the last item can't lose an update or deadlock.
- **Shift close** saves the expected cash at the moment of closing, so a reprinted shift report never changes.
- **Card charges** cannot be part of the sale's database transaction (the money moves at the gateway), so each
  attempt is its own row, committed before and after the terminal is used, and the sale's payment row points
  at it (unique: one charge pays for one thing). The charge row is locked while it is attached, and a take-back
  or refund locks the same row to put its own attempt on record before anything is sent; a charge with an
  attempt that is still on its way, or that got no answer, cannot be attached or taken back again. So a charge
  is never used for a sale while it is being voided, and never refunded twice at once. Any answer from the
  gateway is final (approved, or not charged); no answer at all is "unknown", and so is an error raised by the
  SDK after the request went out. A return sends its card refund while only the sale row is locked: the product
  rows are locked afterwards, so other registers keep selling during the wait for the gateway. The helper gets
  the key and the request on its standard input, never on a command line.

## Database migrations

```powershell
dotnet tool restore
cd src/ShmeshPOS
dotnet ef migrations add <Name> --output-dir Data/Migrations
dotnet ef migrations script --idempotent -o ../../scripts/migrate.sql   # for DBA-applied upgrades
```

## Tests

```powershell
dotnet test
# Integration tests (create/drop a throwaway database; role needs CREATEDB):
$env:SHMESHPOS_TEST_CONNECTION = "Host=localhost;Username=shmesh_pos;Password=<password>"
dotnet test
```

## Roadmap

All five phases are built: foundation, selling, payment, administration, and reports/receipts/backups/
deployment, plus customer accounts, spreadsheet import and the 10-item main screen.
Phase 6 added hold/retrieve, returns and refunds, and the cash drawer. Phase 7 added shifts with opening
float and closing cash count, discounts, split payments, and stock tracking.
Version 0.4.0 added the Cardknox card terminal. Version 0.4.1 added Cardknox's payment screen for registers
without a terminal (typed cards and USB swipers). Version 0.5.0 added Send Feedback, which collects what the
people at the registers write in a Google Sheet. Version 0.5.1 made the feedback form take only a phone number
that a telephone can have. Version 0.5.2 added Add Customer in Reports, which gives a finished sale its customer.
Version 0.5.5 made a refund to an account go only to the customer the Returns screen showed.
