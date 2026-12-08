<script setup lang="ts">
/** 点 👎 后在回答下面出现：选一个原因、可选补一句。见 features/outcomes/store.ts。 */
import { ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { outcomes, sendReason, skipReason } from './store'

const props = defineProps<{ messageId: string }>()
const { t } = useI18n()
const reason = ref('')
const comment = ref('')
</script>

<template>
  <div class="outcome-ask" @click.stop>
    <p class="ask">{{ t('ui.outcomes.ask') }}</p>
    <div class="chips">
      <button
        v-for="r in outcomes.reasons"
        :key="r"
        type="button"
        class="chip"
        :class="{ on: reason === r }"
        :aria-pressed="reason === r"
        @click="reason = reason === r ? '' : r"
      >{{ t(`ui.outcomes.reasons.${r}`) }}</button>
    </div>
    <input v-model="comment" class="comment" maxlength="200" :placeholder="t('ui.outcomes.comment')" @keydown.enter="sendReason(props.messageId, reason, comment)" />
    <div class="actions">
      <button type="button" class="link" @click="skipReason">{{ t('ui.outcomes.skip') }}</button>
      <button type="button" class="primary" :disabled="!reason && !comment.trim()" @click="sendReason(props.messageId, reason, comment)">{{ t('ui.outcomes.send') }}</button>
    </div>
  </div>
</template>

<style scoped>
.outcome-ask {
  display: flex;
  flex-direction: column;
  gap: 8px;
  max-width: 520px;
  margin-top: 6px;
  padding: 10px 12px;
  border: 1px solid var(--line);
  border-radius: var(--r-md);
  background: var(--cloth-sunk);
  font-size: calc(13px * var(--font-scale, 1));
}
.ask {
  margin: 0;
  color: var(--ink-soft);
}
.chips {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}
.chip {
  padding: 3px 10px;
  border: 1px solid var(--line);
  border-radius: 999px;
  background: transparent;
  color: var(--ink);
  font: inherit;
  cursor: pointer;
}
.chip.on {
  border-color: var(--action);
  background: var(--action);
  color: var(--action-ink);
}
.comment {
  padding: 6px 8px;
  border: 1px solid var(--line);
  border-radius: 6px;
  background: transparent;
  color: var(--ink);
  font: inherit;
}
.actions {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
}
.link,
.primary {
  padding: 4px 12px;
  border: none;
  border-radius: 6px;
  font: inherit;
  cursor: pointer;
}
.link {
  background: transparent;
  color: var(--ink-soft);
}
.primary {
  background: var(--action);
  color: var(--action-ink);
}
.primary:disabled {
  opacity: 0.5;
  cursor: default;
}
</style>
