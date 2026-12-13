const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const test = require('node:test');

const source = readFileSync(path.join(__dirname, '../../integrations/google-forms/Code.gs'), 'utf8');
const secret = 'demo-only'.repeat(4);
const operationKey = 'a'.repeat(32);

function setup() {
  const responses = [];
  let loseAcknowledgement = false;
  let locked = false;
  const props = { FORM_ID: 'fake-id', FORM_KEY: 'demo', OPERATION_QUESTION_ID: '100', SHARED_SECRET: secret };
  const items = [100, 101].map(id => ({
    getId: () => id, getType: () => 'TEXT', isRequired: () => true,
    asTextItem() { return this; },
    createResponse: value => ({ id, getResponse: () => value })
  }));
  const form = {
    getItems: () => items,
    getResponses: () => responses,
    isAcceptingResponses: () => true,
    createResponse() {
      const answers = new Map();
      const response = {
        withItemResponse: item => answers.set(item.id, item),
        getResponseForItem: item => answers.get(item.getId()),
        getId: () => 'response-' + (responses.indexOf(response) + 1),
        submit() {
          assert.equal(locked, true);
          responses.push(this);
          if (loseAcknowledgement) {
            loseAcknowledgement = false;
            throw new Error('response saved before network failure');
          }
          return this;
        }
      };
      return response;
    }
  };
  const context = vm.createContext({
    FormApp: { ItemType: { TEXT: 'TEXT' }, openById: () => form },
    ContentService: { MimeType: { JSON: 'json' }, createTextOutput: json => ({ setMimeType: () => json }) },
    PropertiesService: { getScriptProperties: () => ({ getProperties: () => props }) },
    LockService: { getScriptLock: () => ({
      tryLock() {
        if (locked) return false;
        locked = true;
        return true;
      },
      releaseLock() { locked = false; }
    }) }
  });
  vm.runInContext(source, context);
  const post = (override = {}) => JSON.parse(context.doPost({ postData: { contents: JSON.stringify({
    secret, operationKey, formKey: 'demo', answers: [{ questionId: '101', value: 'DEMO001' }], ...override
  }) } }));

  return { post, responses, loseNextAcknowledgement() { loseAcknowledgement = true; } };
}

test('stores one response for a repeated operation key even if acknowledgement is lost', () => {
  const { post, responses, loseNextAcknowledgement } = setup();
  loseNextAcknowledgement();
  assert.deepEqual(post(), { ok: false, code: 'temporary' });
  assert.deepEqual(post(), { ok: true, responseId: 'response-1' });
  assert.deepEqual(post(), { ok: true, responseId: 'response-1' });
  assert.equal(responses.length, 1);
});

test('rejects unauthorized requests and unknown, missing, or duplicate questions before submit', () => {
  const { post, responses } = setup();
  assert.equal(post({ secret: 'wrong' }).code, 'unauthorized');
  assert.equal(post({ formKey: 'unregistered' }).code, 'invalid_request');
  assert.equal(post({ answers: [{ questionId: '999', value: 'DEMO001' }] }).code, 'invalid_answers');
  assert.equal(post({ answers: [
    { questionId: '101', value: 'one' }, { questionId: '101', value: 'two' }
  ] }).code, 'invalid_answers');
  assert.equal(responses.length, 0);
});
