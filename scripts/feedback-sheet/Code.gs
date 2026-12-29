/**
 * Shmesh POS feedback and store registrations -> this Google Sheet.
 *
 * The POS sends each feedback to this script's web address as a small JSON message; the script adds it as one
 * row to the tab named "Feedback". How to set it up is in README.md beside this file.
 *
 * A store's server sends its registration to the same address: the store's details and the computer's machine
 * ID. The script looks the machine ID up in the tab named "Registrations". A machine it does not know gets a
 * new row; a machine it knows has its row brought up to date. There is one row for each machine.
 *
 * The address is not a secret (it is inside every installed POS), so nothing that arrives is trusted: only
 * messages shaped like the POS's are written, every value is cut to a fixed length, a value can never become
 * a formula, the same feedback is never written twice, and there is a limit on rows per day.
 *
 * Column A of both tabs is a tick box named "Delete". Ticking it twice, in the sheet, deletes that whole row.
 * It is a button for whoever keeps the sheet; nothing a POS sends can tick it.
 */

var SHEET_NAME = 'Feedback';
var APP_NAME = 'ShmeshPOS';
var DELETE_HEADER = 'Delete';  // column A of both tabs: a tick box that deletes its row when ticked twice
var DELETE_SECONDS = 30;       // how long after the first tick the second one still counts
var DELETE_ARMED = 'delete-armed';
var HEADERS = [DELETE_HEADER, 'Received', 'Store', 'Register', 'User', 'Version', 'Kind', 'Message', 'Phone', 'E-mail', 'Written on the register', 'Id'];
var KINDS = ['Problem', 'Idea', 'Other'];

var MAX_MESSAGE = 2000;        // the POS allows the same
var MAX_PHONE = 30;
var MAX_EMAIL = 100;
var MAX_NAME = 100;
var MAX_BODY = 40000;          // characters in one request
var MAX_ROWS_PER_DAY = 300;    // more than this in one day is not feedback; the POS keeps the rest and tries again

var REGISTRATION = 'registration';   // the "type" of a message that is a registration and not feedback
var REGISTRATIONS_NAME = 'Registrations';
var REGISTRATION_HEADERS = [DELETE_HEADER, 'First registered', 'Last seen', 'Machine ID', 'Store', 'Address', 'Phone', 'E-mail', 'Contact',
  'Computer', 'Register', 'Version', 'Windows', 'Made from', 'Times seen'];
var MACHINE_COLUMN = 4;
var MAX_ADDRESS = 200;
var MAX_NEW_MACHINES_PER_DAY = 200;  // machines never seen before
var MAX_UPDATES_PER_DAY = 3000;      // a registered machine says it is there each time its POS starts

/**
 * Run this once from the editor (choose "setup" at the top, then Run). It asks for your permission, remembers
 * which spreadsheet this is, and makes the "Feedback" and "Registrations" tabs with their headings. Tabs made
 * by an earlier version of this script get their "Delete" column. Running it again changes nothing.
 */
function setup() {
  var book = SpreadsheetApp.getActiveSpreadsheet();
  PropertiesService.getScriptProperties().setProperty('SHEET_ID', book.getId());
  var lock = LockService.getScriptLock();
  if (!lock.tryLock(20000)) throw new Error('The sheet is busy. Run setup again in a moment.');
  try {
    sheet_();
    registrations_();
    SpreadsheetApp.flush();
  } finally {
    lock.releaseLock();
  }
}

/**
 * Google runs this by itself whenever someone changes a cell in the spreadsheet. A tick in column A of the
 * "Feedback" or "Registrations" tab is the Delete button of that row, and it is pressed twice: the first tick
 * is unticked again and a note says which row is about to go; a second tick on the same row within
 * DELETE_SECONDS deletes the whole row. Anything else that is edited is left alone.
 *
 * It asks this way, and not with a Yes/No question, because Google stops a script that waits for an answer
 * here ("Error resuming script execution"), and then nothing is deleted at all.
 */
function onEdit(e) {
  try {
    var range = e && e.range;
    if (!range || range.getColumn() !== 1 || range.getRow() < 2) return;
    if (range.getNumRows() !== 1 || range.getNumColumns() !== 1) return;   // a pasted block is not a click
    var sheet = range.getSheet();
    var name = sheet.getName();
    if (name !== SHEET_NAME && name !== REGISTRATIONS_NAME) return;
    if (String(sheet.getRange(1, 1, 1, 1).getValues()[0][0]) !== DELETE_HEADER) return;
    if (range.getValue() !== true) return;

    // Unticked straight away: the box is a button, not a mark that stays.
    range.setValue(false);
    var row = range.getRow();
    var keyColumn = name === SHEET_NAME ? HEADERS.length : MACHINE_COLUMN;   // the feedback's id, or the machine ID
    var storeColumn = name === SHEET_NAME ? 3 : 5;
    var key = String(sheet.getRange(row, keyColumn, 1, 1).getValues()[0][0]);
    var store = String(sheet.getRange(row, storeColumn, 1, 1).getValues()[0][0]);
    var which = 'row ' + row + ' of ' + name + (store ? ' (' + store + ')' : '');

    if (!secondTick_(name + '|' + row + '|' + key)) {
      var note = 'Tick the same box again within ' + DELETE_SECONDS + ' seconds to delete ' + which + '.';
      if (name === REGISTRATIONS_NAME) note += ' A computer that still runs the POS registers again the next time its POS starts.';
      return say_(note, 'Delete this row?', DELETE_SECONDS);
    }

    var lock = LockService.getScriptLock();
    if (!lock.tryLock(20000)) return say_('The sheet is busy. Nothing was deleted; tick the box twice again.');
    try {
      // Only the row that was ticked is ever deleted: if the rows moved in this moment, nothing is.
      if (String(sheet.getRange(row, keyColumn, 1, 1).getValues()[0][0]) !== key) {
        return say_('The sheet changed in the meantime. Nothing was deleted; tick the box twice again.');
      }
      sheet.deleteRow(row);
      SpreadsheetApp.flush();
    } finally {
      lock.releaseLock();
    }
    say_('Deleted ' + which + '.', 'Row deleted');
  } catch (err) {
    console.error(err);
    // Said in the sheet as well, so that a tick that does nothing is never a riddle.
    say_('The row was not deleted: ' + err, 'Delete did not work', 20);
  }
}

/**
 * True when this is the second tick on the same row within DELETE_SECONDS. A first tick is remembered and
 * answered with false. Where Google gives the script nowhere to remember it, one tick is the decision.
 */
function secondTick_(what) {
  var cache;
  try {
    cache = CacheService.getScriptCache();
    if (cache.get(DELETE_ARMED) === what) {
      cache.remove(DELETE_ARMED);
      return true;
    }
    cache.put(DELETE_ARMED, what, DELETE_SECONDS);
    return false;
  } catch (nowhere) {
    console.warn(nowhere);
    return true;
  }
}

/** A short note in the corner of the sheet; never a reason for anything to fail. */
function say_(text, title, seconds) {
  try {
    SpreadsheetApp.getActiveSpreadsheet().toast(text, title || 'Shmesh POS', seconds || 8);
  } catch (quiet) {
    console.log(text);
  }
}

/** Opening the address in a browser shows this, which proves the web app is deployed and open to anyone. */
function doGet() {
  return answer_({ ok: true, service: 'Shmesh POS feedback', registrations: true, deleteBox: true });
}

/** One feedback from a POS, or the registration of a store's server. */
function doPost(e) {
  try {
    var body = e && e.postData && e.postData.contents;
    if (!body || body.length > MAX_BODY) return refuse_('nothing was sent, or too much');

    var data;
    try {
      data = JSON.parse(body);
    } catch (notJson) {
      return refuse_('not a feedback message');
    }
    if (!data || typeof data !== 'object' || data.app !== APP_NAME) return refuse_('not a feedback message');
    if (data.type === REGISTRATION) return register_(data);

    var id = text_(data.id, 64, false);
    if (!/^[A-Za-z0-9-]{8,64}$/.test(id)) return refuse_('the feedback has no id');
    var message = text_(data.message, MAX_MESSAGE, true);
    if (!message) return refuse_('the feedback has no message');
    // Both are a must. The POS checks them more closely; here it is enough that they are there.
    var phone = text_(data.phone, MAX_PHONE, false);
    if (phone.replace(/[^0-9]/g, '').length < 7) return refuse_('the feedback has no phone number');
    var email = text_(data.email, MAX_EMAIL, false);
    if (!/^[^@\s]+@[^@\s]+$/.test(email)) return refuse_('the feedback has no e-mail address');
    var kind = text_(data.kind, 20, false);
    if (KINDS.indexOf(kind) < 0) kind = 'Other';
    var written = new Date(text_(data.written, 40, false));

    var lock = LockService.getScriptLock();
    if (!lock.tryLock(20000)) return later_('the sheet is busy');
    try {
      var sheet = sheet_();
      // The POS sends again when it did not get the answer; the row is already there.
      if (has_(sheet, id)) return answer_({ ok: true, duplicate: true });
      if (!room_('', MAX_ROWS_PER_DAY)) return later_('the limit for one day has been reached');

      sheet.appendRow([
        false,
        new Date(),
        safe_(text_(data.store, MAX_NAME, false)),
        safe_(text_(data.register, MAX_NAME, false)),
        safe_(text_(data.user, MAX_NAME, false)),
        safe_(text_(data.version, 20, false)),
        kind,
        safe_(message),
        safe_(phone),
        safe_(email),
        isNaN(written.getTime()) ? '' : written,
        id
      ]);
      box_(sheet);
      SpreadsheetApp.flush();
      return answer_({ ok: true });
    } finally {
      lock.releaseLock();
    }
  } catch (err) {
    // The details are for you (Apps Script -> Executions), not for whoever called the address.
    console.error(err);
    return later_('the sheet could not be written');
  }
}

/**
 * The registration of a store's server. The machine ID decides: a machine that is not in the tab yet is added,
 * and the answer says "known": false; a machine that is there has its row brought up to date, and the answer
 * says "known": true. Either way the answer has "registered": true, which is what the POS waits for.
 */
function register_(data) {
  var machine = text_(data.machine, 40, false).toUpperCase();
  if (!/^[0-9A-F]{4}(-[0-9A-F]{4}){5}$/.test(machine)) return refuse_('the registration has no machine id');
  var store = text_(data.store, MAX_NAME, false);
  if (!store) return refuse_('the registration has no store name');
  // The POS checks these more closely; here it is enough that they are there.
  var phone = text_(data.phone, MAX_PHONE, false);
  if (phone.replace(/[^0-9]/g, '').length < 7) return refuse_('the registration has no phone number');
  var email = text_(data.email, MAX_EMAIL, false);
  if (!/^[^@\s]+@[^@\s]+$/.test(email)) return refuse_('the registration has no e-mail address');
  var basis = text_(data.basis, 8, false).toUpperCase();
  if (!/^[WFBDR]{1,4}$/.test(basis)) basis = '';

  var details = [
    machine,
    safe_(store),
    safe_(text_(data.address, MAX_ADDRESS, false)),
    safe_(phone),
    safe_(email),
    safe_(text_(data.contact, MAX_NAME, false)),
    safe_(text_(data.computer, MAX_NAME, false)),
    safe_(text_(data.register, MAX_NAME, false)),
    safe_(text_(data.version, 20, false)),
    safe_(text_(data.windows, MAX_NAME, false)),
    basis
  ];

  var lock = LockService.getScriptLock();
  if (!lock.tryLock(20000)) return later_('the sheet is busy');
  try {
    var sheet = registrations_();
    var now = new Date();
    var row = machineRow_(sheet, machine);
    if (row === 0) {
      if (!room_('NEW_', MAX_NEW_MACHINES_PER_DAY)) return later_('the limit for one day has been reached');
      sheet.appendRow([false, now, now].concat(details, [1]));
      box_(sheet);
      SpreadsheetApp.flush();
      return answer_({ ok: true, registered: true, known: false });
    }

    if (!room_('SEEN_', MAX_UPDATES_PER_DAY)) return later_('the limit for one day has been reached');
    // The tick box and "First registered" stay as they are; everything after them is as the machine says now.
    var seen = Number(sheet.getRange(row, REGISTRATION_HEADERS.length, 1, 1).getValues()[0][0]) || 1;
    sheet.getRange(row, 3, 1, REGISTRATION_HEADERS.length - 2).setValues([[now].concat(details, [seen + 1])]);
    SpreadsheetApp.flush();
    return answer_({ ok: true, registered: true, known: true });
  } finally {
    lock.releaseLock();
  }
}

/** The "Registrations" tab, made (with its headings) when it is not there yet. */
function registrations_() {
  var book = book_();
  var sheet = book.getSheetByName(REGISTRATIONS_NAME);
  if (!sheet) sheet = book.insertSheet(REGISTRATIONS_NAME);
  if (sheet.getLastRow() === 0) {
    sheet.getRange(1, 1, 1, REGISTRATION_HEADERS.length).setValues([REGISTRATION_HEADERS]);
    try {
      // Only how it looks; a row is written whether or not this works.
      sheet.getRange(1, 1, 1, REGISTRATION_HEADERS.length).setFontWeight('bold');
      sheet.setFrozenRows(1);
      sheet.getRange('B:C').setNumberFormat('yyyy-mm-dd hh:mm');
      // Plain text, so that a phone number keeps its leading zero or plus sign.
      sheet.getRange('D:N').setNumberFormat('@');
      sheet.setColumnWidth(1, 60);
      sheet.setColumnWidth(4, 240);
      sheet.setColumnWidth(6, 320);
    } catch (looks) {
      console.warn(looks);
    }
  } else {
    deleteColumn_(sheet);
  }
  return sheet;
}

/**
 * A tab made by an earlier version of this script has no "Delete" column: it gets one, in front of everything
 * else, with a tick box in every row that is there. What was in the tab moves one column to the right, with
 * its formats and with any columns you added yourself.
 */
function deleteColumn_(sheet) {
  if (String(sheet.getRange(1, 1, 1, 1).getValues()[0][0]) === DELETE_HEADER) return;
  sheet.insertColumnBefore(1);
  sheet.getRange(1, 1, 1, 1).setValues([[DELETE_HEADER]]);
  var last = sheet.getLastRow();
  if (last > 1) sheet.getRange(2, 1, last - 1, 1).insertCheckboxes();
  try {
    sheet.getRange(1, 1, 1, 1).setFontWeight('bold');
    sheet.setColumnWidth(1, 60);
  } catch (looks) {
    console.warn(looks);
  }
}

/** The row that was just added gets its tick box. */
function box_(sheet) {
  try {
    sheet.getRange(sheet.getLastRow(), 1, 1, 1).insertCheckboxes();
  } catch (looks) {
    // The row is there; it only has the word FALSE where its tick box would be.
    console.warn(looks);
  }
}

/** The row this machine ID is in, or 0 when the tab does not have it. */
function machineRow_(sheet, machine) {
  var last = sheet.getLastRow();
  if (last < 2) return 0;
  var found = sheet.getRange(2, MACHINE_COLUMN, last - 1, 1).createTextFinder(machine).matchEntireCell(true).findNext();
  return found === null ? 0 : found.getRow();
}

/** The spreadsheet this script belongs to. */
function book_() {
  var book = SpreadsheetApp.getActiveSpreadsheet();
  if (book) return book;
  var id = PropertiesService.getScriptProperties().getProperty('SHEET_ID');
  if (!id) throw new Error('Run setup once from the editor first.');
  return SpreadsheetApp.openById(id);
}

/** The "Feedback" tab, made (with its headings) when it is not there yet. */
function sheet_() {
  var book = book_();
  var sheet = book.getSheetByName(SHEET_NAME);
  if (!sheet) sheet = book.insertSheet(SHEET_NAME);
  if (sheet.getLastRow() === 0) {
    sheet.getRange(1, 1, 1, HEADERS.length).setValues([HEADERS]);
    try {
      // Only how it looks; a row is written whether or not this works.
      sheet.getRange(1, 1, 1, HEADERS.length).setFontWeight('bold');
      sheet.setFrozenRows(1);
      sheet.getRange('B:B').setNumberFormat('yyyy-mm-dd hh:mm');
      sheet.getRange('K:K').setNumberFormat('yyyy-mm-dd hh:mm');
      // Plain text, so that a phone number keeps its leading zero or plus sign.
      sheet.getRange('C:J').setNumberFormat('@');
      sheet.getRange('L:L').setNumberFormat('@');
      sheet.getRange('H:H').setWrap(true);
      sheet.setColumnWidth(1, 60);
      sheet.setColumnWidth(8, 520);
    } catch (looks) {
      console.warn(looks);
    }
  } else {
    deleteColumn_(sheet);
  }
  return sheet;
}

/** True when a row with this id is already in the sheet. */
function has_(sheet, id) {
  var last = sheet.getLastRow();
  if (last < 2) return false;
  return sheet.getRange(2, HEADERS.length, last - 1, 1).createTextFinder(id).matchEntireCell(true).findNext() !== null;
}

/**
 * Counts today's rows of one kind; false once that kind's limit for the day is reached. The kind is a prefix
 * for where the count is kept: '' for feedback, 'NEW_' for new machines, 'SEEN_' for machines seen again.
 */
function room_(kind, max) {
  var props = PropertiesService.getScriptProperties();
  var today = Utilities.formatDate(new Date(), Session.getScriptTimeZone(), 'yyyy-MM-dd');
  var count = props.getProperty(kind + 'DAY') === today ? Number(props.getProperty(kind + 'COUNT')) || 0 : 0;
  if (count >= max) return false;
  props.setProperty(kind + 'DAY', today);
  props.setProperty(kind + 'COUNT', String(count + 1));
  return true;
}

/** A value as plain text: trimmed, no control characters, never longer than max. Line breaks stay only in the message. */
function text_(value, max, keepLines) {
  if (typeof value !== 'string' && typeof value !== 'number') return '';
  var text = String(value).replace(/\r\n?/g, '\n');
  text = keepLines ? text.replace(/[\u0000-\u0009\u000B-\u001F\u007F]/g, ' ') : text.replace(/[\u0000-\u001F\u007F]/g, ' ');
  text = text.replace(/^\s+|\s+$/g, '');
  return text.length > max ? text.substring(0, max) : text;
}

/**
 * A cell that begins with = is a formula to Google Sheets (and + - @ are to other spreadsheet programs), so a
 * value that begins with one of them gets an apostrophe in front, which makes it plain text.
 */
function safe_(text) {
  return /^[=+\-@]/.test(text) ? "'" + text : text;
}

function answer_(result) {
  return ContentService.createTextOutput(JSON.stringify(result)).setMimeType(ContentService.MimeType.JSON);
}

/** Not written, and sending it again would not help. */
function refuse_(why) {
  return answer_({ ok: false, retry: false, error: why });
}

/** Not written this time; the POS keeps it and sends it again later. */
function later_(why) {
  return answer_({ ok: false, retry: true, error: why });
}
