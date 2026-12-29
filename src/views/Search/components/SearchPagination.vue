<template>
    <div v-if="show" class="search-pagination shrink-0 flex items-center justify-center h-[60px]">
        <ButtonGroup class="shadow-lg rounded-lg">
            <Button variant="outline" size="sm" :disabled="prevDisabled" @click="$emit('prev')">
                <ArrowLeft />
                <span v-if="mobile">{{ t('table.pagination.previous') }}</span>
                <template v-else>
                    <Kbd class="ml-1">{{ isMac ? '⌥' : 'Alt' }}</Kbd>
                    <Kbd>←</Kbd>
                </template>
            </Button>
            <Button variant="outline" size="sm" :disabled="nextDisabled" @click="$emit('next')">
                <span v-if="mobile">{{ t('table.pagination.next') }}</span>
                <template v-else>
                    <Kbd class="ml-1">{{ isMac ? '⌥' : 'Alt' }}</Kbd>
                    <Kbd>→</Kbd>
                </template>
                <ArrowRight />
            </Button>
        </ButtonGroup>
    </div>
</template>

<script setup>
    import { ArrowLeft, ArrowRight } from 'lucide-vue-next';
    import { useI18n } from 'vue-i18n';
    import { Button } from '@/components/ui/button';
    import { ButtonGroup } from '@/components/ui/button-group';
    import { Kbd } from '@/components/ui/kbd';

    const { t } = useI18n();
    const mobile = !!window.vrcxMobile;
    const isMac = navigator.platform.toUpperCase().indexOf('MAC') >= 0;

    defineProps({
        show: { type: Boolean, default: false },
        prevDisabled: { type: Boolean, default: true },
        nextDisabled: { type: Boolean, default: true }
    });

    defineEmits(['prev', 'next']);
</script>
