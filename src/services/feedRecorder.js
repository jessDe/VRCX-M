import { dockerAccount } from './docker';

// Standalone sync can have a temporary lease. With Docker selected there is
// only one recorder, including while reconnecting.
let owner = '';
let expires = 0;

export function setFeedRecorder(account = '', until = 0) {
    owner = account;
    expires = Math.min(until, Date.now() + 150000);
}

export function serverRecordsFeed(account) {
    return !!account && (account === dockerAccount.value || (account === owner && Date.now() < expires));
}
