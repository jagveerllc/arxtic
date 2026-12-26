// @ts-check
// The stub's providers (CONTRACTS C41.1): one import line each, added by the agent that owns the provider.
import channels from './channels.mjs';
import confluence from './confluence.mjs';
import example from './example.mjs';
import github from './github.mjs';
import google from './google.mjs';
import jira from './jira.mjs';
import linear from './linear.mjs';
import mail from './mail.mjs';
import notion from './notion.mjs';
import push from './push.mjs';
import slack from './slack.mjs';

/** @type {import('../server.mjs').Provider[]} */
export const providers = [
  example,
  github,
  google,
  notion,
  slack,
  jira,
  confluence,
  linear,
  mail,
  channels,
  push,
];
