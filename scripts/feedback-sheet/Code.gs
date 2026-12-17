/**
 * Shmesh POS feedback -> this Google Sheet.
 *
 * The POS sends each feedback to this script's web address as a small JSON message; the script adds it as one
 * row to the tab named "Feedback". How to set it up is in README.md beside this file.
 *
 * The address is not a secret (it is inside every installed POS), so nothing that arrives is trusted: only
 * messages shaped like the POS's are written, every value is cut to a fixed length, a value can never become
 * a formula, the same feedback is never written twice, and there is a limit on rows per day.
 */

var SHEET_NAME = 'Feedback';
var APP_NAME = 'ShmeshPOS';
var HEADERS = ['Received', 'Store', 'Register', 'User', 'Version', 'Kind', 'Message', 'Phone', 'E-mail', 'Written on the register', 'Id'];
var KINDS = ['Problem', 'Idea', 'Other'];

var MAX_MESSAGE = 2000;        // the POS allows the same
var MAX_PHONE = 30;
var MAX_EMAIL = 100;
var MAX_NAME = 100;
var MAX_BODY = 40000;          // characters in one request
var MAX_ROWS_PER_DAY = 300;    // more than this in one day is not feedback; the POS keeps the rest and tries again

/**
 * Run this once from the editor (choose "setup" at the top, then Run) before deploying. It asks for your
 * permission, remembers which spreadsheet this is, and makes the "Feedback" tab with its headings.
 */
function setup() {
  var book = SpreadsheetApp.getActiveSpreadsheet();
  PropertiesService.getScriptProperties().setProperty('SHEET_ID', book.getId());
  sheet_();
}

/** Opening the address in a browser shows this, which proves the web app is deployed and open to anyone. */
function doGet() {
  return answer_({ ok: true, service: 'Shmesh POS feedback' });
}

/** One feedback from a POS. */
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
      if (!room_()) return later_('the limit for one day has been reached');

      sheet.appendRow([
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
      sheet.getRange('A:A').setNumberFormat('yyyy-mm-dd hh:mm');
      sheet.getRange('J:J').setNumberFormat('yyyy-mm-dd hh:mm');
      // Plain text, so that a phone number keeps its leading zero or plus sign.
      sheet.getRange('B:I').setNumberFormat('@');
      sheet.getRange('K:K').setNumberFormat('@');
      sheet.getRange('G:G').setWrap(true);
      sheet.setColumnWidth(7, 520);
    } catch (looks) {
      console.warn(looks);
    }
  }
  return sheet;
}

/** True when a row with this id is already in the sheet. */
function has_(sheet, id) {
  var last = sheet.getLastRow();
  if (last < 2) return false;
  return sheet.getRange(2, HEADERS.length, last - 1, 1).createTextFinder(id).matchEntireCell(true).findNext() !== null;
}

/** Counts today's rows; false once the day's limit is reached. */
function room_() {
  var props = PropertiesService.getScriptProperties();
  var today = Utilities.formatDate(new Date(), Session.getScriptTimeZone(), 'yyyy-MM-dd');
  var count = props.getProperty('DAY') === today ? Number(props.getProperty('COUNT')) || 0 : 0;
  if (count >= MAX_ROWS_PER_DAY) return false;
  props.setProperty('DAY', today);
  props.setProperty('COUNT', String(count + 1));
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
