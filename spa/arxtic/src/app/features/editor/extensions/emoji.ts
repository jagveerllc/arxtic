import { Extension } from '@tiptap/core';
import { PluginKey } from '@tiptap/pm/state';
import { Suggestion, type SuggestionOptions } from '@tiptap/suggestion';
import type { MenuItem } from '../menus/suggestion-menu';

export interface EmojiItem extends MenuItem {
  emoji: string;
}

/** Common emoji by shortcode. Emoji are plain text in the document (the schema has no emoji node). */
const EMOJI: [string, string][] = [
  ['smile', '😄'],
  ['grin', '😁'],
  ['joy', '😂'],
  ['wink', '😉'],
  ['blush', '😊'],
  ['heart_eyes', '😍'],
  ['thinking', '🤔'],
  ['neutral_face', '😐'],
  ['sweat_smile', '😅'],
  ['cry', '😢'],
  ['sob', '😭'],
  ['angry', '😠'],
  ['scream', '😱'],
  ['sunglasses', '😎'],
  ['partying_face', '🥳'],
  ['upside_down', '🙃'],
  ['eyes', '👀'],
  ['thumbsup', '👍'],
  ['thumbsdown', '👎'],
  ['clap', '👏'],
  ['wave', '👋'],
  ['pray', '🙏'],
  ['raised_hands', '🙌'],
  ['ok_hand', '👌'],
  ['muscle', '💪'],
  ['point_right', '👉'],
  ['point_up', '☝️'],
  ['handshake', '🤝'],
  ['heart', '❤️'],
  ['broken_heart', '💔'],
  ['fire', '🔥'],
  ['sparkles', '✨'],
  ['star', '⭐'],
  ['tada', '🎉'],
  ['rocket', '🚀'],
  ['zap', '⚡'],
  ['bulb', '💡'],
  ['boom', '💥'],
  ['100', '💯'],
  ['check', '✅'],
  ['white_check_mark', '✅'],
  ['x', '❌'],
  ['warning', '⚠️'],
  ['no_entry', '⛔'],
  ['question', '❓'],
  ['exclamation', '❗'],
  ['heavy_plus_sign', '➕'],
  ['heavy_minus_sign', '➖'],
  ['arrow_right', '➡️'],
  ['arrow_left', '⬅️'],
  ['arrow_up', '⬆️'],
  ['arrow_down', '⬇️'],
  ['link', '🔗'],
  ['lock', '🔒'],
  ['key', '🔑'],
  ['bell', '🔔'],
  ['pushpin', '📌'],
  ['memo', '📝'],
  ['pencil', '✏️'],
  ['book', '📖'],
  ['bookmark', '🔖'],
  ['calendar', '📅'],
  ['clock', '🕒'],
  ['hourglass', '⏳'],
  ['chart', '📈'],
  ['chart_down', '📉'],
  ['bar_chart', '📊'],
  ['moneybag', '💰'],
  ['dollar', '💵'],
  ['email', '📧'],
  ['phone', '📞'],
  ['computer', '💻'],
  ['gear', '⚙️'],
  ['wrench', '🔧'],
  ['hammer', '🔨'],
  ['bug', '🐛'],
  ['package', '📦'],
  ['mag', '🔍'],
  ['globe', '🌍'],
  ['house', '🏠'],
  ['coffee', '☕'],
  ['pizza', '🍕'],
  ['cake', '🍰'],
  ['trophy', '🏆'],
  ['medal', '🏅'],
  ['dart', '🎯'],
  ['construction', '🚧'],
  ['recycle', '♻️'],
  ['robot', '🤖'],
  ['brain', '🧠'],
  ['seedling', '🌱'],
  ['sun', '☀️'],
  ['cloud', '☁️'],
  ['rain', '🌧️'],
  ['snowflake', '❄️'],
  ['rainbow', '🌈'],
  ['moon', '🌙'],
];

export const EMOJI_ITEMS: EmojiItem[] = EMOJI.map(([name, emoji]) => ({
  key: name,
  label: `:${name}:`,
  glyph: emoji,
  emoji,
}));

export function filterEmoji(query: string, limit = 8): EmojiItem[] {
  const q = query.toLowerCase();
  const prefix = EMOJI_ITEMS.filter((e) => e.key.startsWith(q));
  const rest = EMOJI_ITEMS.filter((e) => !prefix.includes(e) && e.key.includes(q));
  return [...prefix, ...rest].slice(0, limit);
}

export const emojiSuggestionKey = new PluginKey('emojiSuggestion');

export interface EmojiOptions {
  render: SuggestionOptions<EmojiItem, EmojiItem>['render'];
}

/** `:name` after a space or at the start of a line suggests emoji; picking one inserts the character. */
export const EmojiSuggestion = Extension.create<EmojiOptions>({
  name: 'emojiSuggestion',

  addOptions() {
    return { render: undefined };
  },

  addProseMirrorPlugins() {
    return [
      Suggestion<EmojiItem, EmojiItem>({
        editor: this.editor,
        pluginKey: emojiSuggestionKey,
        char: ':',
        allowSpaces: false,
        minQueryLength: 2,
        items: ({ query }) => filterEmoji(query),
        allow: ({ state, range, editor }) =>
          editor.isEditable && !state.doc.resolve(range.from).parent.type.spec.code,
        command: ({ editor, range, props }) => {
          editor.chain().focus().insertContentAt(range, props.emoji).run();
        },
        render: this.options.render,
      }),
    ];
  },
});
