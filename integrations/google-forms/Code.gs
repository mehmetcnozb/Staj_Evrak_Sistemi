function doPost(e) {
  let input;
  try {
    const body = e?.postData?.contents;
    if (!body || body.length > 65536) return failure('invalid_request');
    input = JSON.parse(body);
  } catch {
    return failure('invalid_request');
  }

  const settings = PropertiesService.getScriptProperties().getProperties();
  if (!settings.SHARED_SECRET || settings.SHARED_SECRET.length < 32) return failure('configuration');
  if (!secretsMatch(input?.secret, settings.SHARED_SECRET)) return failure('unauthorized');
  if (!settings.FORM_ID || !settings.FORM_KEY || !/^\d+$/.test(settings.OPERATION_QUESTION_ID))
    return failure('configuration');
  if (input.formKey !== settings.FORM_KEY || typeof input.operationKey !== 'string' ||
      !/^[a-f0-9]{32}$/.test(input.operationKey) || !Array.isArray(input.answers) || !input.answers.length)
    return failure('invalid_request');

  const lock = LockService.getScriptLock();
  if (!lock.tryLock(8000)) return failure('busy');
  try {
    const form = FormApp.openById(settings.FORM_ID);
    const items = form.getItems();
    const keyItem = items.find(item => String(item.getId()) === settings.OPERATION_QUESTION_ID);
    if (!keyItem || keyItem.getType() !== FormApp.ItemType.TEXT) return failure('configuration');

    const previous = form.getResponses().find(response =>
      response.getResponseForItem(keyItem)?.getResponse() === input.operationKey);
    if (previous) return success(previous.getId());
    if (!form.isAcceptingResponses()) return failure('closed');

    const response = form.createResponse();
    response.withItemResponse(keyItem.asTextItem().createResponse(input.operationKey));
    const answers = new Map();
    for (const answer of input.answers) {
      if (typeof answer?.questionId !== 'string' || answer.questionId === settings.OPERATION_QUESTION_ID ||
          answers.has(answer.questionId) || typeof answer.value !== 'string' || !answer.value.trim())
        return failure('invalid_answers');
      answers.set(answer.questionId, answer.value);
    }

    try {
      for (const item of items) {
        if (item.getId() === keyItem.getId()) continue;
        const question = asQuestion(item);
        const id = String(item.getId());
        if (answers.has(id)) {
          if (!question) return failure('invalid_answers');
          response.withItemResponse(question.create(answers.get(id)));
          answers.delete(id);
        } else if (question?.required) {
          return failure('invalid_answers');
        }
      }
    } catch {
      return failure('invalid_answers');
    }
    if (answers.size) return failure('invalid_answers');
    return success(response.submit().getId());
  } catch {
    // İstek yeniden gelirse işlem anahtarıyla önceden oluşturulan yanıt bulunur.
    return failure('temporary');
  } finally {
    lock.releaseLock();
  }
}

function asQuestion(item) {
  const t = FormApp.ItemType;
  switch (item.getType()) {
    case t.TEXT: return question(item.asTextItem());
    case t.PARAGRAPH_TEXT: return question(item.asParagraphTextItem());
    case t.LIST: return choiceQuestion(item.asListItem());
    case t.MULTIPLE_CHOICE: return choiceQuestion(item.asMultipleChoiceItem());
    case t.CHECKBOX: return choiceQuestion(item.asCheckboxItem(), true);
    case t.DATE: {
      const dateItem = item.asDateItem();
      return question(dateItem, value => {
        const zone = Session.getScriptTimeZone();
        const date = Utilities.parseDate(value, zone, 'yyyy-MM-dd');
        if (Utilities.formatDate(date, zone, 'yyyy-MM-dd') !== value) throw new Error('date');
        return dateItem.createResponse(date);
      });
    }
    case t.PAGE_BREAK:
    case t.SECTION_HEADER:
    case t.IMAGE:
    case t.VIDEO:
      return null;
    default:
      throw new Error('unsupported question type');
  }
}

function question(item, create = value => item.createResponse(value)) {
  return { required: item.isRequired(), create };
}

function choiceQuestion(item, multiple = false) {
  return question(item, value => {
    const choices = new Set(item.getChoices().map(choice => choice.getValue()));
    const selected = multiple ? value.split(',').map(part => part.trim()) : [value];
    if (selected.some(option => !choices.has(option))) throw new Error('choice');
    return item.createResponse(multiple ? selected : value);
  });
}

function secretsMatch(provided, expected) {
  if (typeof provided !== 'string' || provided.length !== expected.length) return false;
  let difference = 0;
  for (let index = 0; index < expected.length; index++)
    difference |= provided.charCodeAt(index) ^ expected.charCodeAt(index);
  return difference === 0;
}

function success(responseId) {
  return json({ ok: true, responseId });
}

function failure(code) {
  return json({ ok: false, code });
}

function json(result) {
  return ContentService.createTextOutput(JSON.stringify(result)).setMimeType(ContentService.MimeType.JSON);
}

// Form sahibi bu işlevi editörde çalıştırarak ayarlarda kullanılacak soru kimliklerini görür.
function logQuestionIds() {
  const formId = PropertiesService.getScriptProperties().getProperty('FORM_ID');
  for (const item of FormApp.openById(formId).getItems())
    console.log(item.getId(), String(item.getType()), item.getTitle());
}
